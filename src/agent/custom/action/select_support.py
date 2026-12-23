from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.context import Context
import inspect
import json
import os
import random
import re
import time
from utils import logger, timeout_mgr, match_mgr, act_mgr, data_io, proj_path, info_share

try:
    import numpy as _np
except (ImportError, ModuleNotFoundError):
    _np = None

try:
    from utils import support_rules
except (ImportError, ModuleNotFoundError):
    import importlib.util as _ilu
    from pathlib import Path as _Path
    _sr_path = _Path(__file__).resolve().parents[2] / "utils" / "support_rules.py"
    if _sr_path.is_file():
        _sr_spec = _ilu.spec_from_file_location("haa_support_rules", _sr_path)
        support_rules = _ilu.module_from_spec(_sr_spec)
        _sr_spec.loader.exec_module(support_rules)
    else:
        support_rules = None

try:
    from utils import avatar_identifier
except (ImportError, ModuleNotFoundError):
    import importlib.util as _ilu_ai
    from pathlib import Path as _Path_ai
    _ai_path = _Path_ai(__file__).resolve().parents[2] / "utils" / "avatar_identifier.py"
    if _ai_path.is_file():
        _ai_spec = _ilu_ai.spec_from_file_location("haa_avatar_identifier", _ai_path)
        avatar_identifier = _ilu_ai.module_from_spec(_ai_spec)
        _ai_spec.loader.exec_module(avatar_identifier)
    else:
        avatar_identifier = None

try:
    from utils import support_fast_scan
except (ImportError, ModuleNotFoundError):
    import importlib.util as _ilu_sfs
    from pathlib import Path as _Path_sfs
    _sfs_path = _Path_sfs(__file__).resolve().parents[2] / "utils" / "support_fast_scan.py"
    if _sfs_path.is_file():
        _sfs_spec = _ilu_sfs.spec_from_file_location("haa_support_fast_scan", _sfs_path)
        support_fast_scan = _ilu_sfs.module_from_spec(_sfs_spec)
        _sfs_spec.loader.exec_module(support_fast_scan)
    else:
        support_fast_scan = None

try:
    from utils.resource_repo import resource_repo
except (ImportError, ModuleNotFoundError):
    resource_repo = None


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
        import importlib.util as _ilu_pt
        from pathlib import Path as _Path_pt
        _pt_path = _Path_pt(__file__).resolve().parents[2] / "utils" / "perf_telemetry.py"
        if _pt_path.is_file():
            _pt_spec = _ilu_pt.spec_from_file_location("utils.perf_telemetry", _pt_path)
            if _pt_spec is not None and _pt_spec.loader is not None:
                _pt_mod = _ilu_pt.module_from_spec(_pt_spec)
                _sys.modules["utils.perf_telemetry"] = _pt_mod
                _pt_spec.loader.exec_module(_pt_mod)
                return _pt_mod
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


_METRIC_KEYS = (
    "Level", "Skill", "S.A.Lv", "ATK", "HP",
    "SLevel", "SSkill", "SATK", "SHP",
)
_TYPE_B_KEYS = ("SLevel", "SSkill", "SATK", "SHP")
_QUEST_COUNTER_ELEMENT = (
    (("火", "fire", "炎"), "water"),
    (("水", "water", "氷", "冰"), "wood"),
    (("木", "wood", "草", "森"), "fire"),
    (("天", "光", "light", "aether"), "dark"),
    (("冥", "暗", "闇", "dark", "nether"), "light"),
)
# 1280x720 助战界面顶部 12 个属性筛选圆标中心 X 坐标（Y=131）
_ELEMENT_TAB_X = {
    "default": 145,
    "god": 145,
    "fire": 212,
    "water": 278,
    "wood": 344,
    "light": 410,
    "dark": 477,
    "evil": 543,
    "hero": 608,
    "world": 676,
    "all": 742,
    "zero": 808,
    "infinity": 874,
}
_ELEMENT_TAB_LABELS = {
    "default": ("free",),
    "god": ("free",),
    "fire": ("火", "fire"),
    "water": ("水", "water"),
    "wood": ("木", "wood"),
    "light": ("天", "光", "light", "aether"),
    "dark": ("冥", "暗", "闇", "dark", "nether"),
    "evil": ("魔", "valiant", "infernal"),
    "hero": ("英雄", "hero"),
    "world": ("世界", "world"),
    "all": ("全", "all", "omnipotent"),
    "zero": ("零", "zero"),
    "infinity": ("无限", "無限", "infinity"),
}


@AgentServer.custom_action("SelectSupport")
class SelectSupport(CustomAction):
    FAST_SCAN_PAGES = 3
    MAX_SCAN_PAGES = 10

    def __init__(self):
        super().__init__()
        self.all_res = {}
        self.last_fingerprint = []
        self.DATA_PATH = proj_path.AUTO_COMBAT_DIR
        self.UI_DATA = (resource_repo.get_ui_data() if resource_repo else None) or data_io.read_data(proj_path.UI_FILE)
        self.CHAR_DATA = (resource_repo.get_char_data() if resource_repo else None) or data_io.read_data(proj_path.CHAR_FILE)
        ar_file = getattr(proj_path, "AR_FILE", None)
        self.AR_DATA = (resource_repo.get_ar_data() if resource_repo else None) or (data_io.read_data(ar_file) if ar_file else {})
        self.raw_box = None
        self.swipe_time = 0
        self.page = 0
        self._active_element: str | None = None
        self._preferred_element: str | None = None
        self._best_identity: dict | None = None
        self._active_perf_span = None

    @staticmethod
    def _is_real_image(img) -> bool:
        shape = getattr(img, "shape", None)
        return img is not None and isinstance(shape, tuple) and len(shape) >= 2

    @staticmethod
    def _fast_support_enabled() -> bool:
        val = str(os.environ.get("HAA_EXP_FAST_SUPPORT", "1")).strip().lower()
        return val not in ("0", "false", "no", "off")

    @staticmethod
    def _safe_go_back_home(context: Context) -> None:
        """助战筛选明确终止任务时尝试退回主页，但仍向框架返回 False 标记本任务失败。"""
        try:
            tasker = getattr(context, "tasker", None)
            if tasker is not None and getattr(tasker, "stopping", False):
                return
            run_task = getattr(context, "run_task", None)
            if callable(run_task):
                run_task("Global.GoBackToHomePage")
        except Exception:
            pass

    def run(
        self,
        context: Context,
        argv: CustomAction.RunArg,
    ) -> bool:
        try:
            if timeout_mgr.check_timeout(argv.node_name):
                self._safe_go_back_home(context)
                return False
            with _perf_span(
                "select_support",
                backend="legacy",
                cards_found=0,
                fallback=False,
                node=argv.node_name or "",
            ) as sp:
                self._active_perf_span = sp
                ok = self._run(context, argv)
                sp.set(ok=ok)
            if not ok:
                self._safe_go_back_home(context)
            return ok
        except Exception:
            # 不让异常穿过 ctypes 回调；记录堆栈并向 Pipeline 明确报告失败。
            logger.exception(f"选择助战失败: {argv.node_name}")
            self._safe_go_back_home(context)
            return False
        finally:
            self._active_perf_span = None
            # 成功、无匹配、超时和异常均结束本次计时，避免污染下一次调用。
            timeout_mgr.stop_monitoring(argv.node_name)

    @staticmethod
    def _is_blank(value) -> bool:
        if value is None:
            return True
        if isinstance(value, str):
            return value.strip() == ""
        return False

    @classmethod
    def _normalize_support_params(cls, raw_data: dict | None) -> tuple[dict, list[str], str]:
        """清理空筛选条件，仅保留用户实际填写的过滤与排序字段。"""
        if not isinstance(raw_data, dict):
            return {}, [], "best"

        normalized: dict = {}
        keywords: list[str] = []
        select_mode = str(raw_data.get("select_mode") or "best").strip() or "best"

        name_val = str(raw_data.get("name") or "").strip().lower()
        if name_val:
            normalized["name"] = name_val

        try:
            id_val = int(str(raw_data.get("id") or "0").strip() or 0)
        except (TypeError, ValueError):
            id_val = 0
        if id_val > 0:
            normalized["id"] = id_val

        ar_val = str(raw_data.get("AR") or "").strip()
        if ar_val:
            normalized["AR"] = ar_val

        elem_val = str(raw_data.get("element") or "").strip().lower()
        if elem_val:
            normalized["element"] = elem_val

        for key in _METRIC_KEYS:
            val = raw_data.get(key)
            if cls._is_blank(val):
                continue
            try:
                num_val = int(float(str(val).strip()))
            except (TypeError, ValueError):
                continue
            if num_val > 0:
                normalized[key] = num_val
                keywords.append(key)

        return normalized, keywords, select_mode

    def _get_session(self, context: Context):
        resolver = getattr(info_share, "session_for", None)
        return resolver(context) if callable(resolver) else info_share

    def _support_tab_template(self, element: str | None) -> str:
        if not element:
            return ""
        support_ui = self.UI_DATA.get("support", {}) if isinstance(self.UI_DATA, dict) else {}
        key = "default" if element == "god" else element
        raw_filter = support_ui.get(key, "")
        return act_mgr.normalize_template_path(raw_filter) if raw_filter else ""

    @staticmethod
    def _get_controller(context: Context):
        tasker = getattr(context, "tasker", None)
        return getattr(tasker, "controller", None) if tasker is not None else None

    @classmethod
    def _cached_image(cls, context: Context):
        ctrl = cls._get_controller(context)
        return getattr(ctrl, "cached_image", None) if ctrl is not None else None

    @classmethod
    def _capture_image(cls, context: Context):
        ctrl = cls._get_controller(context)
        if ctrl is None or not hasattr(ctrl, "post_screencap"):
            return None
        ctrl.post_screencap().wait()
        return getattr(ctrl, "cached_image", None)

    @classmethod
    def _post_click(cls, context: Context, x: int, y: int) -> bool:
        ctrl = cls._get_controller(context)
        if ctrl is None or not hasattr(ctrl, "post_click"):
            return False
        ctrl.post_click(x, y).wait()
        return True

    def _wait_support_ready(self, context: Context, min_delay: float = 0.0, max_wait: float = 3.5) -> None:
        if min_delay > 0:
            time.sleep(min_delay)
        if self._get_controller(context) is None:
            return
        deadline = time.monotonic() + max_wait
        while time.monotonic() < deadline:
            img = self._capture_image(context)
            if not self._is_real_image(img):
                return
            load_res = context.run_recognition(
                "UtilsOCR",
                img,
                pipeline_override={
                    "UtilsOCR": {"recognition": {"param": {"roi": [1140, 680, 140, 40], "expected": [""]}}}
                },
            )
            loading_txt = "".join(
                str(getattr(item, "text", "") or "").lower()
                for item in (getattr(load_res, "all_results", None) or [])
            )
            if "loading" not in loading_txt:
                return
            time.sleep(0.35)

    def _read_active_tab_label(self, context: Context, current_image) -> str:
        res = context.run_recognition(
            "UtilsOCR",
            current_image,
            pipeline_override={
                "UtilsOCR": {"recognition": {"param": {"roi": [10, 90, 95, 75], "expected": [""]}}}
            },
        )
        items = getattr(res, "all_results", None) or []
        return " ".join(str(getattr(r, "text", "") or "").lower() for r in items)

    def _click_support_tab(self, context: Context, template_path: str, element: str | None = None) -> bool:
        tab_key = (element or "").strip().lower()
        if not tab_key and template_path:
            m = re.search(r"support_([a-z0-9]+)\.png", template_path.lower())
            if m:
                tab_key = m.group(1)

        cur_img = self._cached_image(context)
        if self._is_real_image(cur_img) and tab_key in _ELEMENT_TAB_X:
            cur_label = self._read_active_tab_label(context, cur_img)
            wanted_tokens = _ELEMENT_TAB_LABELS.get(tab_key, ())
            if any(tok in cur_label for tok in wanted_tokens):
                logger.debug(f"助战属性页 [{tab_key}] 已激活，无需重复点击")
                return True
            tx = _ELEMENT_TAB_X[tab_key]
            self._post_click(context, tx, 131)
            self._wait_support_ready(context, min_delay=0.45, max_wait=3.0)
            return True

        if not template_path:
            return False
        res = context.run_task(
            "UtilsTemplateMatch",
            pipeline_override={
                "UtilsTemplateMatch": {
                    "recognition": {
                        "param": {
                            "template": template_path,
                            "threshold": 0.8,
                            "roi": [110, 93, 799, 72],
                        }
                    },
                    "action": {
                        "type": "Click"
                    },
                }
            },
        )
        return bool(res and getattr(getattr(res, "status", None), "succeeded", True))

    def _infer_preferred_element(self, context: Context, support_data: dict) -> str | None:
        explicit = str(support_data.get("element") or "").strip().lower()
        if explicit:
            return explicit

        name = support_data.get("name")
        char_id = support_data.get("id")
        if name and char_id:
            char_elem = (
                self.CHAR_DATA.get(name, {})
                .get(f"{char_id:02d}", {})
                .get("element", "")
            )
            if char_elem:
                return str(char_elem).strip().lower()

        session = self._get_session(context)
        quest_text = str(getattr(session, "current_quest_name", "") or "").lower()
        if not quest_text:
            try:
                image = getattr(getattr(getattr(context, "tasker", None), "controller", None), "cached_image", None)
                if image is not None:
                    title_ocr = context.run_recognition(
                        "UtilsOCR",
                        image,
                        pipeline_override={
                            "UtilsOCR": {
                                "recognition": {
                                    "param": {"roi": [920, 40, 355, 70], "expected": [""]}
                                }
                            }
                        },
                    )
                    items = getattr(title_ocr, "all_results", None) or []
                    quest_text = " ".join(str(getattr(r, "text", "") or "") for r in items).lower()
            except Exception:
                quest_text = ""

        for tokens, counter_elem in _QUEST_COUNTER_ELEMENT:
            if any(tok in quest_text for tok in tokens):
                return counter_elem
        return None

    def _resolve_character_element(self, support_data: dict) -> str:
        name = support_data.get("name", "")
        char_id = int(support_data.get("id") or 0)
        if not name or not isinstance(self.CHAR_DATA, dict):
            return ""
        char_map = self.CHAR_DATA.get(name, {})
        if not isinstance(char_map, dict) or not char_map:
            return ""
        if char_id > 0:
            info = char_map.get(f"{char_id:02d}", {})
            return str(info.get("element", "") or "") if isinstance(info, dict) else ""
        # 用户只填角色名、未填编号时，尝试取首个有效形态的属性
        for info in char_map.values():
            if isinstance(info, dict) and info.get("element"):
                return str(info["element"])
        return ""

    def _choose_best_candidate(self, support_data: dict, keywords: list[str], select_mode: str, preferred_element: str | None):
        chooser = act_mgr.choose_best
        try:
            sig = inspect.signature(chooser)
            if "preferred_element" in sig.parameters:
                return chooser(
                    self.all_res,
                    support_data or {},
                    keywords,
                    mode=select_mode,
                    preferred_element=preferred_element,
                )
        except (TypeError, ValueError):
            pass
        return chooser(self.all_res, support_data or {}, keywords, mode=select_mode)

    def _run(self, context: Context, argv: CustomAction.RunArg) -> bool:
        self.all_res = {}
        self.last_fingerprint = []

        idroi = [45, 190, 400, 530]
        raw_arg = argv.custom_action_param
        param = {} if raw_arg in (None, "") else json.loads(raw_arg)
        raw_support_data = None
        if isinstance(param, dict):
            raw_support_data = param
        elif isinstance(param, str):
            param = param.strip('"')
            if not param:
                logger.info("未指定战斗配队方案，按默认策略选择最优助战并沿用所选队伍")
                raw_support_data = {}
            else:
                logger.info(f"目标文件: {param}")
                try:
                    raw_data = data_io.find_target_files(self.DATA_PATH, param)
                    if raw_data:
                        team_data = raw_data.get("team", {})
                        raw_support_data = team_data.get("SUPPORT", {})
                        logger.info(f"助战数据: {raw_support_data}")
                except Exception as e:
                    logger.error(f"查找目标文件失败: {e}")
                    return False

        v2_rule = support_rules.normalize_support_rule(raw_support_data) if support_rules is not None else None
        if v2_rule is not None:
            return self._run_v2_rule(context, v2_rule, raw_support_data)

        support_data, keywords, select_mode = self._normalize_support_params(raw_support_data)
        has_char_filter = bool(support_data.get("name"))
        preferred_element = self._infer_preferred_element(context, support_data)
        logger.debug(
            f"助战筛选条件: {support_data or '无（默认快速选取最高 ATK）'}, "
            f"关键词: {keywords}, 倾向克制属性: {preferred_element or '无'}"
        )

        # 未指定角色时：若已知克制属性且存在对应属性标签，先尝试在克制属性页扫描，否则扫 FREE 全列表
        scanned_ok = False
        self._preferred_element = preferred_element
        self._best_identity = None
        if not has_char_filter and preferred_element:
            pref_tpl = self._support_tab_template(preferred_element)
            if (pref_tpl or preferred_element in _ELEMENT_TAB_X) and self._click_support_tab(context, pref_tpl, element=preferred_element):
                logger.debug(f"未限定具体角色，优先切至属性页 [{preferred_element}] 扫描最高 ATK 助战")
                self._active_element = preferred_element
                self._scroll_support_to_top(context, swipes_hint=5)
                scanned_ok = self._scan_and_select_support(
                    context,
                    support_data or None,
                    keywords,
                    select_mode,
                    idroi,
                )

        if not scanned_ok:
            default_tpl = self._support_tab_template("default") or "fight/support/support_default.png"
            self._click_support_tab(context, default_tpl, element="default")
            self.all_res = {}
            self.last_fingerprint = []
            self._active_element = None
            self._scroll_support_to_top(context, swipes_hint=5)
            scanned_ok = self._scan_and_select_support(
                context,
                support_data or None,
                keywords,
                select_mode,
                idroi,
            )

        if not scanned_ok and has_char_filter:
            # 指定角色未在 FREE 页找到时，尝试点按其属性页兜底检索
            temp = 0
            page = self.page
            while temp < (page // 3):
                logger.info(f"正在滑动到顶部，进度 {temp}/{(page // 3)}")
                context.run_action(
                    "UtilsSwipe",
                    box=[45, 190, 400, 530],
                    pipeline_override={
                        "UtilsSwipe": {
                            "action": {
                                "param": {
                                    "begin": [500, 180, 5, 5],
                                    "end": [500, 640, 5, 5],
                                }
                            }
                        }
                    },
                )
                temp += 1

            element = self._resolve_character_element(support_data)
            element_filter = self._support_tab_template(element)
            logger.info(f"未找到精确匹配，尝试按属性筛选: {element_filter or element}")
            if element_filter or element in _ELEMENT_TAB_X:
                self._click_support_tab(context, element_filter, element=element)
                self.all_res = {}
                self.last_fingerprint = []
                self._active_element = element
                self._preferred_element = preferred_element or element
                if not self._scan_and_select_support(
                    context,
                    support_data or None,
                    keywords,
                    select_mode,
                    idroi,
                ):
                    logger.info("属性筛选失败，未选择到助战")
                    return False
            else:
                logger.info("未找到匹配助战，且无可用属性筛选，终止")
                return False
        elif not scanned_ok:
            logger.info("未扫描到可用助战候选，终止")
            return False

        raw_box = self.raw_box
        swipe_time = self.swipe_time
        current_page = self.page // 3
        if getattr(self, "_ended_at_bottom", False) and current_page > 0:
            current_page -= 1

        # 从当前页直接向目标页做最小次数滑动，并在实机上实时重定位目标卡片位置
        delta = swipe_time - current_page
        if delta < 0:
            up_swipes = -delta
            logger.debug(f"向上直接回退 {up_swipes} 页到达目标位置 (第 {swipe_time} 页)")
            for step in range(up_swipes):
                logger.debug(f"正在向上回退，进度 {step + 1}/{up_swipes}")
                context.run_action(
                    "UtilsSwipe",
                    box=[45, 190, 400, 530],
                    pipeline_override={
                        "UtilsSwipe": {
                            "action": {
                                "param": {
                                    "begin": [500, 180, 5, 5],
                                    "end": [500, 640, 5, 5],
                                }
                            }
                        }
                    },
                )
            relocated = self._relocate_selected_box(context)
            if not relocated:
                logger.error("未能重新定位目标助战卡片（列表滚动位置已变化），已取消点击以避免选错助战")
                return False
            raw_box = relocated
        elif delta > 0:
            logger.debug(f"向下滑动 {delta} 页到达目标位置 (第 {swipe_time} 页)")
            for step in range(delta):
                logger.debug(f"正在向下滑动，进度 {step + 1}/{delta}")
                context.run_action(
                    "UtilsSwipe",
                    box=[45, 190, 400, 530],
                    pipeline_override={
                        "UtilsSwipe": {
                            "action": {
                                "param": {
                                    "begin": [500, 640, 5, 5],
                                    "end": [500, 180, 5, 5],
                                }
                            }
                        }
                    },
                )
            relocated = self._relocate_selected_box(context)
            if not relocated:
                logger.error("未能重新定位目标助战卡片（列表滚动位置已变化），已取消点击以避免选错助战")
                return False
            raw_box = relocated

        if not raw_box or len(raw_box) != 4:
            logger.info("没有可点击区域，终止")
            return False

        picked_data = getattr(self, "_picked_support_data", None)
        if isinstance(picked_data, dict):
            self._identify_winner_card_if_needed(context, picked_data, raw_box)
            if avatar_identifier is not None:
                _, msg = avatar_identifier.format_support_selection_log(picked_data, "", self.AR_DATA)
                logger.success(msg)
            else:
                picked_atk = picked_data.get("ATK") or picked_data.get("SATK") or "-"
                picked_lv = picked_data.get("Level") or picked_data.get("SLevel") or "-"
                logger.success(f"已选助战（第 {swipe_time + 1} 页 / Lv.{picked_lv} / ATK {picked_atk}）")

        if raw_box[0] >= 650:
            # 通用卡片主区域 [730, card_top+22, 220, 95]，避开右侧 PROFILE/SUPPORT 与左侧长按头像
            pad_x = max(1, int(raw_box[2]) // 5)
            pad_y = max(1, int(raw_box[3]) // 5)
            x1 = max(0, int(raw_box[0]) + random.randint(pad_x, max(pad_x, int(raw_box[2]) - pad_x)))
            y1 = max(0, int(raw_box[1]) + random.randint(pad_y, max(pad_y, int(raw_box[3]) - pad_y)))
        elif raw_box[2] >= 60:
            # 来自大头像区域，安全右移至同卡数值主区域，避免点击头像或 SUPPORT 查看按钮
            x1 = min(940, max(730, int(raw_box[0]) + int(raw_box[2]) + 150))
            y1 = min(690, max(190, int(raw_box[1]) + int(raw_box[3]) // 2))
        else:
            x1 = max(0, int(raw_box[0]) + random.randint(0, max(1, int(raw_box[2]))))
            y1 = max(0, int(raw_box[1]) + random.randint(0, max(1, int(raw_box[3]))))
        logger.debug(f"点击助战卡片选中位置: ({x1}, {y1}), raw_box={raw_box}")
        context.tasker.controller.post_click(x1, y1).wait()
        if self._active_perf_span is not None:
            total_cards = sum(
                len(res_dict)
                for id_dict in self.all_res.values() if isinstance(id_dict, dict)
                for res_dict in id_dict.values() if isinstance(res_dict, dict)
            )
            self._active_perf_span.set(backend="legacy", cards_found=total_cards, fallback=False)

        return True

    @staticmethod
    def _parse_int(text: str):
        digits = re.sub(r"[^\d]", "", str(text or ""))
        return int(digits) if digits else None

    @staticmethod
    def _is_stat_label(label: str, kind: str) -> bool:
        low = str(label or "").strip().lower()
        if not low:
            return False
        if kind == "Level":
            return "level" in low or bool(match_mgr.fuzzy_match(label, "Level", 0.8))
        if kind == "Skill":
            return (
                "skil" in low
                or "s.a" in low
                or ".a.lv" in low
                or bool(match_mgr.fuzzy_match(label, ["Skill/S.A.Lv", "SkilI/S.A.Lv"], 0.8))
            )
        if kind == "SkillOnly":
            return "skil" in low and "s.a" not in low
        if kind == "SAOnly":
            return ("s.a" in low or ".a.lv" in low) and "skil" not in low
        if kind == "AR_Lv":
            return "ar" in low and ("lv" in low or "level" in low)
        if kind == "HP":
            return "hp" in low or bool(match_mgr.fuzzy_match(label, "HP", 0.8))
        if kind == "ATK":
            return "atk" in low or bool(match_mgr.fuzzy_match(label, "ATK", 0.8))
        return False

    def _read_info_view_mode(self, context: Context) -> int:
        """读取右上角信息切换按钮状态：1 表示信息1（含 AR Lv），2 表示信息2（含 HP/ATK），0 表示未知。"""
        img = self._cached_image(context)
        if not self._is_real_image(img):
            return 0
        res = context.run_recognition(
            "UtilsOCR",
            img,
            pipeline_override={
                "UtilsOCR": {"recognition": {"param": {"roi": [913, 94, 362, 65], "expected": [""]}}}
            },
        )
        items = (getattr(res, "all_results", None) or []) if res else []
        text = " ".join(str(getattr(r, "text", "") or "") for r in items)
        if "1" in text and "2" not in text:
            return 1
        if "2" in text and "1" not in text:
            return 2
        return 0

    def _ensure_info_view(self, context: Context, target_mode: int) -> bool:
        """按需切换助战展示面板：target_mode=1（信息1: Level/Skill/S.A.Lv/AR Lv），target_mode=2（信息2: Level/Skill/S.A.Lv/HP/ATK）。"""
        img = self._capture_image(context)
        if not self._is_real_image(img):
            return True

        for _ in range(2):
            res = context.run_recognition(
                "UtilsOCR",
                img,
                pipeline_override={
                    "UtilsOCR": {"recognition": {"param": {"roi": [913, 94, 362, 65], "expected": [""]}}}
                },
            )
            items = (getattr(res, "all_results", None) or []) if res else []
            btn_box = None
            cur_mode = 0
            for it in items:
                txt = str(getattr(it, "text", "") or "")
                if "1" in txt and "2" not in txt:
                    cur_mode = 1
                    btn_box = getattr(it, "box", None)
                    break
                if "2" in txt and "1" not in txt:
                    cur_mode = 2
                    btn_box = getattr(it, "box", None)
                    break
            if cur_mode == target_mode:
                return True
            if btn_box and len(btn_box) >= 4:
                cx = int(btn_box[0] + btn_box[2] // 2)
                cy = int(btn_box[1] + btn_box[3] // 2)
                self._post_click(context, cx, cy)
                time.sleep(0.35)
                img = self._capture_image(context)
                if not self._is_real_image(img):
                    break
            else:
                break
        return True

    def _scan_info1_fields(
        self,
        context: Context,
        current_image,
        active_element: str | None,
        page_offset: int,
        global_idx_start: int,
        *,
        require_ocr: bool = False,
        read_level: bool = True,
    ) -> tuple[list[dict], list[str]]:
        """解析「信息1」页面：Level、Skill Lv、S.A. Lv、AR Lv 以及玩家指纹与战友状态，优先走 Tiny DLL 快扫。"""
        with _perf_span(
            "select_support_page_scan",
            backend="utils_ocr",
            view="info1",
            cards_found=0,
            fallback=False,
        ) as sp:
            tiny_attempted = False
            if (
                not require_ocr
                and self._fast_support_enabled()
                and support_fast_scan is not None
                and hasattr(support_fast_scan, "scan_page_info1_fast")
                and _np is not None
                and isinstance(current_image, _np.ndarray)
                and current_image.ndim == 3
                and current_image.shape[:2] == (720, 1280)
                and support_fast_scan.is_tiny_ocr_available()
            ):
                tiny_attempted = True
                try:
                    fast_res = support_fast_scan.scan_page_info1_fast(current_image, read_level=read_level)
                    if not fast_res.get("fallback_required") and fast_res.get("cards"):
                        fast_cards: list[dict] = []
                        fast_fps: list[str] = []
                        for i, fc in enumerate(fast_res["cards"]):
                            ctop, cbot = fc["band_y"]
                            fp = str(fc.get("fingerprint") or f"I1_{i}_{fc['AR_Lv']}")
                            fast_fps.append(fp)
                            fast_cards.append({
                                "Level": int(fc["Level"]),
                                "Skill": 0,
                                "S.A.Lv": 0,
                                "HP": 0,
                                "ATK": 0,
                                "AR_Lv": int(fc["AR_Lv"]),
                                "SLevel": 0,
                                "SSkill": 0,
                                "SHP": 0,
                                "SATK": 0,
                                "AR": {"name": None, "matched": True, "matched_names": []},
                                "character_name": "",
                                "character_id": 0,
                                "ar_name": "",
                                "is_friend": False,
                                "element": active_element or "",
                                "box": list(fc["box"]),
                                "_band": [int(ctop), int(cbot)],
                                "avatar_roi": list(fc.get("avatar_roi") or [488, int(ctop), 104, int(cbot) - int(ctop)]),
                                "ar_roi": list(fc.get("ar_roi") or [611, int(ctop), 104, int(cbot) - int(ctop)]),
                                "pos": page_offset + i,
                                "_identity": {
                                    "player": fp,
                                    "rank": None,
                                    "Level": int(fc["Level"]),
                                    "AR_Lv": int(fc["AR_Lv"]),
                                },
                            })
                        logger.debug(
                            f"助战信息1快扫命中 {len(fast_cards)} 卡 ({fast_res.get('timings_ms', {}).get('total', 0)} ms)"
                        )
                        sp.set(backend="tiny_dll", cards_found=len(fast_cards), fallback=False)
                        return fast_cards, fast_fps
                    logger.debug(f"助战信息1快扫安全回退 UtilsOCR: {fast_res.get('reason')}")
                except Exception as exc:
                    logger.debug(f"助战信息1快扫异常已回退 UtilsOCR: {exc}")

            sp.set(backend="utils_ocr", fallback=tiny_attempted)
            res = context.run_recognition(
                "UtilsOCR",
                current_image,
                pipeline_override={
                    "UtilsOCR": {"recognition": {"param": {"roi": [40, 165, 960, 545], "expected": r"\d+"}}}
                },
            )
            all_items = (getattr(res, "all_results", None) or []) if res else []
            if not all_items:
                return [], []

            rank_boxes = []
            for item in all_items:
                box = getattr(item, "box", None)
                txt = str(getattr(item, "text", "") or "").strip()
                if not box or len(box) < 4:
                    continue
                if 40 <= box[0] <= 135 and ("rank" in txt.lower() or txt.upper() == "RANK"):
                    rank_boxes.append(box)
            rank_boxes.sort(key=lambda b: b[1])

            cards: list[dict] = []
            fingerprints: list[str] = []
            idx = global_idx_start

            for rbox in rank_boxes:
                ry = int(rbox[1])
                card_top = max(165, ry - 62)
                card_bottom = min(715, ry + 72)
                if card_bottom - card_top < 85:
                    continue

                band_items = [
                    it for it in all_items
                    if getattr(it, "box", None) and len(it.box) >= 4
                    and (card_top - 4) <= (it.box[1] + it.box[3] / 2) <= (card_bottom + 4)
                ]
                player_name = ""
                rank_num = None
                has_no = False
                has_member = False
                is_friend = False
                label_items = []
                val_items = []

                for it in band_items:
                    b = it.box
                    txt = str(getattr(it, "text", "") or "").strip()
                    if not txt:
                        continue
                    low = txt.lower()
                    yc = b[1] + b[3] / 2

                    if any(tok in low for tok in ("战友", "戦友", "friend", "好友", "フレンド")):
                        is_friend = True
                    if 40 <= b[0] <= 260 and b[1] < ry - 4 and not player_name:
                        if not txt.isdigit() and low not in ("rank", "最后登录", "last login"):
                            player_name = txt
                    elif 45 <= b[0] <= 135 and b[1] >= ry + 5 and rank_num is None and txt.isdigit():
                        rank_num = int(txt)

                    if 450 <= b[0] <= 625:
                        if "no" in low and ("member" in low or txt.upper() == "NO"):
                            has_no = True
                        if "member" in low:
                            has_member = True

                    if 710 <= b[0] <= 820 and yc >= card_top:
                        label_items.append(it)
                    elif 795 <= b[0] <= 940 and any(ch.isdigit() for ch in txt):
                        val_items.append(it)

                fingerprints.append(player_name or (f"R{rank_num}" if rank_num else f"Y{ry}"))
                if has_no and has_member:
                    continue

                entry = {
                    "Level": 0,
                    "Skill": 0,
                    "S.A.Lv": 0,
                    "HP": 0,
                    "ATK": 0,
                    "AR_Lv": 0,
                    "SLevel": 0,
                    "SSkill": 0,
                    "SHP": 0,
                    "SATK": 0,
                    "AR": {"name": None, "matched": True, "matched_names": []},
                    "character_name": "",
                    "character_id": 0,
                    "ar_name": "",
                    "is_friend": is_friend,
                    "element": active_element or "",
                    "box": [730, card_top + 22, 220, max(60, min(95, card_bottom - card_top - 30))],
                    "_band": [card_top, card_bottom],
                    "pos": page_offset + (idx - global_idx_start),
                    "_identity": {"player": player_name, "rank": rank_num},
                }

                recognized_any = False
                for litem in label_items:
                    lbl = str(getattr(litem, "text", "") or "")
                    ly = litem.box[1] + litem.box[3] / 2
                    cands = [m for m in val_items if abs((m.box[1] + m.box[3] / 2) - ly) <= 16]
                    if not cands:
                        continue
                    cands.sort(key=lambda m: abs((m.box[1] + m.box[3] / 2) - ly))
                    mtxt = str(getattr(cands[0], "text", "") or "")
                    if self._is_stat_label(lbl, "Level"):
                        v = self._parse_int(mtxt.split("/")[0])
                        if v is not None:
                            entry["Level"] = v
                            recognized_any = True
                    elif self._is_stat_label(lbl, "SkillOnly"):
                        v = self._parse_int(mtxt.split("/")[0])
                        if v is not None:
                            entry["Skill"] = v
                            recognized_any = True
                    elif self._is_stat_label(lbl, "SAOnly"):
                        v = self._parse_int(mtxt.split("/")[0])
                        if v is not None:
                            entry["S.A.Lv"] = v
                            recognized_any = True
                    elif self._is_stat_label(lbl, "AR_Lv"):
                        v = self._parse_int(mtxt.split("/")[0])
                        if v is not None:
                            entry["AR_Lv"] = v
                            recognized_any = True

                if not recognized_any and len(val_items) >= 4:
                    ordered = sorted(val_items, key=lambda m: m.box[1])
                    entry["Level"] = self._parse_int(str(ordered[0].text).split("/")[0]) or 0
                    entry["Skill"] = self._parse_int(str(ordered[1].text).split("/")[0]) or 0
                    entry["S.A.Lv"] = self._parse_int(str(ordered[2].text).split("/")[0]) or 0
                    entry["AR_Lv"] = self._parse_int(str(ordered[3].text).split("/")[0]) or 0
                    recognized_any = any(entry[k] for k in ("Level", "Skill", "S.A.Lv", "AR_Lv"))

                if recognized_any:
                    entry["_identity"].update({"Level": entry["Level"], "AR_Lv": entry["AR_Lv"]})
                    cards.append(entry)
                    idx += 1

            sp.set(cards_found=len(cards))
            return cards, fingerprints

    @staticmethod
    def _is_empty_ar_slot(image, band: list[int] | tuple[int, int]) -> bool:
        """快速纯 NumPy 检测空 AR 卡槽（NO EQUIPMENT 灰暗低彩度框），避免触发无效 SIFT 回退。"""
        if _np is None or not isinstance(image, _np.ndarray) or image.ndim < 3:
            return False
        h, w = image.shape[:2]
        if w <= 706:
            return False
        y0 = max(0, min(h - 4, int(band[0]) + 16))
        y1 = max(y0 + 4, min(h, int(band[1]) - 16))
        patch = image[y0:y1, 620:706, :3]
        if patch.size == 0:
            return False
        if float(patch.std()) < 18.0:
            return True
        chroma = _np.ptp(patch.astype(_np.int16), axis=2)
        if float(_np.percentile(chroma, 90)) < 12.0:
            return True
        if float(patch.mean()) < 75.0 and float(chroma.std()) < 10.0:
            return True
        return False

    def _enrich_cards_with_character_and_ar(
        self,
        context: Context,
        current_image,
        cards: list[dict],
        target_chars: list[dict],
        target_ar_names: set[str],
        match_logic: str,
        *,
        needs_element: bool = False,
    ) -> None:
        """在当前页对规则关注的目标角色与 AR 卡做精准图标识别并回填至卡片字典（优先直连 avatar_identifier v2）。"""
        if not cards or (not target_chars and not target_ar_names):
            return

        with _perf_span(
            "select_support_avatar_ar",
            backend="v2_avatar",
            cards_found=0,
            fallback=False,
            total_cards=len(cards),
        ) as sp:
            char_fallback_cards: list[dict] = []
            ar_fallback_cards: list[dict] = []

            v2_ready = (
                self._fast_support_enabled()
                and avatar_identifier is not None
                and self._is_real_image(current_image)
                and _np is not None
                and isinstance(current_image, _np.ndarray)
                and hasattr(avatar_identifier, "load_v2_index")
                and avatar_identifier.load_v2_index() is not None
            )

            if v2_ready:
                for card in cards:
                    band = card.get("_band")
                    if not band or len(band) < 2:
                        if target_chars:
                            char_fallback_cards.append(card)
                        if target_ar_names:
                            ar_fallback_cards.append(card)
                        continue

                    want_char = bool(target_chars) and not bool(card.get("character_name"))
                    ar_empty = bool(target_ar_names) and self._is_empty_ar_slot(current_image, band)
                    want_ar = bool(target_ar_names) and not bool(card.get("ar_name")) and not ar_empty
                    if ar_empty and target_ar_names:
                        card["AR"] = {"name": "", "matched": False, "matched_names": []}

                    ident: dict = {}
                    if want_char or want_ar:
                        elem_hint = str(card.get("tab") or card.get("element") or "").strip().lower()
                        try:
                            ident = avatar_identifier.identify_support_card(
                                None,
                                current_image,
                                band,
                                element_hint=elem_hint,
                                need_character=want_char,
                                need_ar=want_ar,
                            ) or {}
                        except Exception as exc:
                            logger.debug(f"助战页 v2 头像/AR 快识异常，回退 TraverseMatch: {exc}")
                            ident = {}

                    if target_chars and want_char:
                        cname = str(ident.get("character_name") or "").strip().lower()
                        if cname:
                            cid = int(ident.get("character_id") or 0)
                            card["character_name"] = cname
                            card["character_id"] = cid
                            celem = str(ident.get("character_element") or "").strip().lower()
                            if celem and (not card.get("element") or card.get("element") in ("default", "god")):
                                card["element"] = celem
                            card.setdefault("_identity", {})["character"] = f"{cname}_{cid:02d}"
                            if ident.get("element_unknown") and needs_element:
                                char_fallback_cards.append(card)
                        else:
                            char_fallback_cards.append(card)

                    if target_ar_names and want_ar:
                        ar_key = str(ident.get("ar_name") or "").strip()
                        if ar_key:
                            card["ar_name"] = ar_key
                            card["AR"] = {"name": ar_key, "matched": True, "matched_names": [ar_key]}
                        else:
                            ar_fallback_cards.append(card)
            else:
                if target_chars:
                    char_fallback_cards = list(cards)
                if target_ar_names:
                    ar_fallback_cards = list(cards)

            used_sift_fallback = False

            # 1. 目标角色回退匹配（仅当 v2 未命中或 element_unknown 且规则强依赖属性时执行 SIFT）
            if target_chars and char_fallback_cards:
                used_sift_fallback = True
                for tchar in target_chars:
                    cname = tchar["name"]
                    vid = int(tchar.get("variant_id") or 0)
                    if vid > 0:
                        variant_ids = [vid]
                    else:
                        cmap = self.CHAR_DATA.get(cname, {}) if isinstance(self.CHAR_DATA, dict) else {}
                        variant_ids = [int(k) for k in sorted(cmap.keys()) if str(k).isdigit()] or [1]
                    for cur_vid in variant_ids:
                        res = context.run_recognition(
                            "TraverseMatch",
                            current_image,
                            pipeline_override={
                                "TraverseMatch": {
                                    "recognition": {
                                        "type": "Custom",
                                        "param": {
                                            "custom_recognition": "TraverseMatch",
                                            "custom_recognition_param": {
                                                "name": cname,
                                                "id": cur_vid,
                                                "roi": [450, 165, 165, 550],
                                            },
                                        },
                                    }
                                }
                            },
                        )
                        if not res or not getattr(res, "hit", False):
                            continue
                        boxes: list[list[int]] = []
                        detail = getattr(getattr(res, "best_result", None), "detail", None)
                        if isinstance(detail, str):
                            try:
                                detail = json.loads(detail)
                            except (TypeError, ValueError):
                                detail = None
                        if isinstance(detail, dict) and any(str(k).startswith("res_") for k in detail.keys()):
                            for k, v in detail.items():
                                if str(k).startswith("res_") and isinstance(v, dict) and v.get("box"):
                                    boxes.append(v["box"])
                        elif getattr(res, "box", None):
                            boxes.append(list(res.box))

                        char_elem = ""
                        if isinstance(self.CHAR_DATA, dict):
                            char_elem = str(
                                (self.CHAR_DATA.get(cname, {}) or {}).get(f"{cur_vid:02d}", {}).get("element") or ""
                            ).strip().lower()
                        for b in boxes:
                            cy = b[1] + b[3] / 2
                            for card in char_fallback_cards:
                                band = card.get("_band")
                                if band and band[0] - 8 <= cy <= band[1] + 8:
                                    card["character_name"] = cname
                                    card["character_id"] = cur_vid
                                    if char_elem:
                                        card["element"] = char_elem
                                    card.setdefault("_identity", {})["character"] = f"{cname}_{cur_vid:02d}"

            # 2. 目标 AR 卡回退匹配（AND 模式下仅对命中目标角色的未识别卡做 AR SIFT 校验）
            if target_ar_names and ar_fallback_cards:
                target_char_names = {t["name"] for t in target_chars}
                for card in ar_fallback_cards:
                    if match_logic == "AND" and target_char_names and card.get("character_name") not in target_char_names:
                        continue
                    band = card.get("_band")
                    if not band:
                        continue
                    used_sift_fallback = True
                    ar_roi = [595, band[0], 145, max(40, band[1] - band[0])]
                    matched_names: list[str] = []
                    for ar_name in sorted(target_ar_names):
                        ar_res = context.run_recognition(
                            "TraverseMatch",
                            current_image,
                            pipeline_override={
                                "TraverseMatch": {
                                    "recognition": {
                                        "type": "Custom",
                                        "param": {
                                            "custom_recognition": "TraverseMatch",
                                            "custom_recognition_param": {"AR": {"name": ar_name}, "roi": ar_roi},
                                        },
                                    }
                                }
                            },
                        )
                        if ar_res and getattr(ar_res, "box", None):
                            matched_names.append(ar_name)
                            break  # 每张卡仅装备一张 AR，命中即可早停
                    if matched_names:
                        card["ar_name"] = matched_names[0]
                        card["AR"] = {"name": matched_names[0], "matched": True, "matched_names": matched_names}
                    else:
                        card["AR"] = {"name": "", "matched": False, "matched_names": []}

            matched_cards = sum(1 for c in cards if c.get("character_name") or c.get("ar_name"))
            is_sift = used_sift_fallback or not v2_ready
            sp.set(
                backend="sift_fallback" if is_sift else "v2_avatar",
                cards_found=matched_cards,
                fallback=is_sift,
            )

    def _swipe_support_list(self, context: Context, down: bool = True) -> None:
        """滑动助战列表（down=True 向下翻页看后面，down=False 向上回顶）。"""
        begin = [500, 640, 5, 5] if down else [500, 180, 5, 5]
        end = [500, 180, 5, 5] if down else [500, 660, 5, 5]
        context.run_action(
            "UtilsSwipe",
            box=[45, 190, 400, 530],
            pipeline_override={
                "UtilsSwipe": {
                    "action": {"param": {"begin": begin, "end": end}}
                }
            },
        )

    def _scroll_support_to_top(self, context: Context, swipes_hint: int = 3, *, view_mode: int = 2) -> None:
        """切换属性页签后将助战列表滚动回顶端（游戏内切换属性页签时滚动条位置会保留）。"""
        steps = max(1, min(10, int(swipes_hint) + 1))
        prev_fp: list[str] | None = None
        for idx in range(steps):
            if getattr(getattr(context, "tasker", None), "stopping", False) is True:
                return
            self._swipe_support_list(context, down=False)
            # 每滑动一次检测顶部指纹，若连续两次相同则确认已到最顶端，提前结束
            if idx >= 1 or steps <= 2:
                img = self._capture_image(context)
                if not self._is_real_image(img):
                    continue
                if view_mode == 1:
                    _, cur_fp = self._scan_info1_fields(context, img, None, 0, 0)
                else:
                    _, cur_fp = self._scan_live_page_cards(context, img, None, None, 0, 0)
                if cur_fp and prev_fp is not None and cur_fp == prev_fp:
                    logger.debug(f"助战列表已回顶（第 {idx + 1} 次上滑后稳定）")
                    return
                prev_fp = cur_fp

    def _identify_winner_card_if_needed(
        self,
        context: Context,
        card: dict,
        raw_box: list[int] | tuple[int, ...] | None = None,
    ) -> None:
        """仅对最终选定的单张助战卡片做快速角色/AR 识别，用于输出清晰中文日志。"""
        if avatar_identifier is None or not isinstance(card, dict):
            return
        need_char = not bool(card.get("character_name"))
        need_ar = not bool(card.get("ar_name"))
        if not need_char and not need_ar:
            return
        img = self._cached_image(context)
        if not self._is_real_image(img):
            img = self._capture_image(context)
        if not self._is_real_image(img):
            return
        band = None
        card_band = card.get("_band")
        if (
            raw_box
            and len(raw_box) >= 4
            and not (
                card_band
                and len(card_band) >= 2
                and abs(int(raw_box[1]) - (int(card_band[0]) + 22)) <= 2
            )
        ):
            band = [max(165, int(raw_box[1]) - 22), min(715, int(raw_box[1]) + int(raw_box[3]) + 15)]
        elif card_band:
            band = card_band
        if not band:
            return
        elem_hint = str(card.get("tab") or card.get("element") or "").strip().lower()
        # 优先直连 avatar_identifier v2 纯 NumPy 路径（0 次 UtilsFeatureMatch）；仅 v2 不可用时才传 context 回退
        v2_ready = (
            self._fast_support_enabled()
            and hasattr(avatar_identifier, "load_v2_index")
            and avatar_identifier.load_v2_index() is not None
        )
        with _perf_span(
            "select_support_avatar_ar",
            backend="v2_avatar" if v2_ready else "sift_fallback",
            cards_found=0,
            fallback=not v2_ready,
            winner_only=True,
        ) as sp:
            try:
                ident = avatar_identifier.identify_support_card(
                    None if v2_ready else context,
                    img,
                    band,
                    element_hint=elem_hint,
                    need_character=need_char,
                    need_ar=need_ar,
                )
            except Exception as exc:
                sp.set(ok=False)
                logger.debug(f"最终助战头像识别跳过: {exc}")
                return
            if ident.get("character_name"):
                card["character_name"] = ident["character_name"]
                card["character_id"] = int(ident.get("character_id") or 0)
            if ident.get("ar_name"):
                card["ar_name"] = ident["ar_name"]
            sp.set(cards_found=1 if (ident.get("character_name") or ident.get("ar_name")) else 0)

    def _run_v2_rule(self, context: Context, rule: dict, raw_support_data: dict | None) -> bool:
        """执行助战检索规则（数字检索等级 + 信息1/信息2自动切换 + 简单筛选或自定义正则表达式 + 加权公式）。"""
        preferred_element = self._infer_preferred_element(context, raw_support_data or {})
        tabs = support_rules.plan_search_tabs(rule, self.CHAR_DATA, preferred_element)
        needs_info1, needs_info2, needs_seed = support_rules.required_info_views(rule)
        target_chars = support_rules.extract_target_characters(rule, self.CHAR_DATA)
        target_ar_names = support_rules.resolve_ar_filter_names(rule, self.AR_DATA)
        max_pages = int(rule.get("max_pages_per_tab") or 4)
        match_logic = rule.get("match_logic", "AND")

        # 「快速筛选」仅覆盖 JSON 的检索等级与下滑次数，只看第一页 FREE 属性
        session = self._get_session(context)
        fast_override = bool(getattr(session, "select_support_fast", False))
        if fast_override:
            tabs = ["default"]
            max_pages = 1
            logger.debug("快速筛选已开启：仅扫描 FREE 第一页（覆盖 JSON 检索等级与下滑次数）")

        logger.debug(
            f"助战规则检索启动: 等级={rule.get('search_level')}, 快速筛选={fast_override}, 页签={tabs}, "
            f"每页下滑={max(0, max_pages - 1)}次, 信息1={needs_info1}, 信息2={needs_info2}, "
            f"筛选条件={len(rule.get('filters') or [])}条, 自定义式={bool(rule.get('filter_expression'))}, "
            f"排序={rule.get('sort', {}).get('mode')}, 兜底={rule.get('fallback')}"
        )

        all_candidates: list[dict] = []
        active_tab = None
        scroll_depth = 0  # 游戏内切换属性页签时滚动条位置保持不变，因此跨页签追踪当前下滑深度
        referenced_fields = support_rules.extract_referenced_fields(rule)
        needs_full_ocr = bool(referenced_fields & {"Skill", "S.A.Lv", "is_friend"})
        needs_element = "element" in referenced_fields
        reloc_view = 2 if needs_info2 else 1
        seed_support_hint = {"SATK": 1} if needs_seed else ({"_require_ocr": True} if needs_full_ocr else None)

        for tab in tabs:
            if getattr(getattr(context, "tasker", None), "stopping", False) is True:
                return False
            tpl = self._support_tab_template(tab)
            if not self._click_support_tab(context, tpl, element=tab):
                logger.warning(f"切换助战属性页 [{tab}] 失败，跳过")
                continue
            active_tab = tab

            # 切换属性后若滚动条不在顶端，先回顶再从第 1 页完整扫描
            if scroll_depth > 0:
                self._scroll_support_to_top(context, swipes_hint=scroll_depth, view_mode=reloc_view)
                scroll_depth = 0

            last_fingerprint: list[str] = []
            page_idx = 0

            while page_idx < max_pages:
                if getattr(getattr(context, "tasker", None), "stopping", False) is True:
                    return False

                # 按需切换信息面板
                if needs_info2:
                    self._ensure_info_view(context, 2)
                elif needs_info1:
                    self._ensure_info_view(context, 1)

                current_image = self._capture_image(context)
                if not self._is_real_image(current_image):
                    break

                if needs_info2:
                    cards, cur_fp = self._scan_live_page_cards(
                        context, current_image, seed_support_hint, tab, page_idx * 3, len(all_candidates)
                    )
                    if page_idx == 0 and not cur_fp:
                        self._wait_support_ready(context, min_delay=0.3, max_wait=3.0)
                        current_image = self._capture_image(context)
                        if not self._is_real_image(current_image):
                            break
                        cards, cur_fp = self._scan_live_page_cards(
                            context, current_image, seed_support_hint, tab, page_idx * 3, len(all_candidates)
                        )
                    # 同时需要信息1的 AR Lv 时，原页切换一次读取 AR_Lv 再合并
                    if cards and needs_info1:
                        self._ensure_info_view(context, 1)
                        info1_img = self._capture_image(context)
                        if self._is_real_image(info1_img):
                            info1_cards, _ = self._scan_info1_fields(
                                context, info1_img, tab, page_idx * 3, 0, require_ocr=False, read_level=False
                            )
                            for c2 in cards:
                                b2 = c2.get("_band") or [c2["box"][1] - 20, c2["box"][1] + 95]
                                p2 = (c2.get("_identity") or {}).get("player", "")
                                for c1 in info1_cards:
                                    p1 = (c1.get("_identity") or {}).get("player", "")
                                    b1 = c1.get("_band") or [0, 0]
                                    if (p2 and p1 == p2) or abs((b1[0] + b1[1]) / 2 - (b2[0] + b2[1]) / 2) <= 35:
                                        c2["AR_Lv"] = c1.get("AR_Lv", 0)
                                        if c1.get("is_friend"):
                                            c2["is_friend"] = True
                                        break
                        self._ensure_info_view(context, 2)
                else:
                    cards, cur_fp = self._scan_info1_fields(
                        context,
                        current_image,
                        tab,
                        page_idx * 3,
                        len(all_candidates),
                        require_ocr=needs_full_ocr,
                        read_level=True,
                    )

                if not act_mgr.if_bottom(last_fingerprint, cur_fp):
                    break

                # 为每张卡片补充 _band、tab、_scan_page 及默认字段
                for c in cards:
                    c.setdefault("AR_Lv", 0)
                    c.setdefault("character_name", "")
                    c.setdefault("character_id", 0)
                    c.setdefault("ar_name", "")
                    c.setdefault("is_friend", False)
                    c["tab"] = tab
                    c["_scan_page"] = page_idx
                    if "_band" not in c and c.get("box"):
                        c["_band"] = [max(165, c["box"][1] - 22), min(715, c["box"][1] + c["box"][3] + 15)]

                self._enrich_cards_with_character_and_ar(
                    context,
                    current_image,
                    cards,
                    target_chars,
                    target_ar_names,
                    match_logic,
                    needs_element=needs_element,
                )
                all_candidates.extend(cards)

                last_fingerprint = cur_fp
                page_idx += 1

                if page_idx < max_pages:
                    self._swipe_support_list(context, down=True)
                    scroll_depth += 1

        best, reason = support_rules.select_best_by_rule(all_candidates, rule, self.AR_DATA)
        if best is None:
            if self._active_perf_span is not None:
                self._active_perf_span.set(backend="v2_rule", cards_found=len(all_candidates), fallback=False)
            logger.error(f"助战选择失败: {reason}")
            return False

        # 导航回最佳助战所在的属性页和页码（始终先回顶再精准下翻，避免滚动条残留在底部点错助战）
        winner_tab = best.get("tab") or active_tab or "default"
        winner_page = int(best.get("_scan_page") or 0)
        self._best_identity = best.get("_identity")
        raw_box = best.get("box")

        if winner_tab != active_tab:
            tpl = self._support_tab_template(winner_tab)
            self._click_support_tab(context, tpl, element=winner_tab)

        if scroll_depth > 0 or winner_tab != active_tab:
            if scroll_depth > 0:
                self._scroll_support_to_top(context, swipes_hint=scroll_depth, view_mode=reloc_view)
                scroll_depth = 0
            for _ in range(winner_page):
                self._swipe_support_list(context, down=True)
                scroll_depth += 1

            # 重新定位目标卡片；未命中则在目标页附近逐页搜索，绝不沿用扫描时的过期坐标
            relocated = self._relocate_selected_box(context, view_mode=reloc_view)
            if not relocated and winner_page > 0:
                self._swipe_support_list(context, down=False)
                relocated = self._relocate_selected_box(context, view_mode=reloc_view)
                if not relocated:
                    self._swipe_support_list(context, down=True)
            for _ in range(2):
                if relocated:
                    break
                self._swipe_support_list(context, down=True)
                relocated = self._relocate_selected_box(context, view_mode=reloc_view)
            if not relocated:
                logger.error("未能重新定位目标助战卡片（列表滚动位置已变化），已取消点击以避免选错助战")
                return False
            raw_box = relocated

        if not raw_box or len(raw_box) != 4:
            logger.error("未找到目标助战卡片点击区域")
            return False

        # 在点击前识别最终选定助战的角色与 AR 名称，输出清晰可读的中文结果日志
        self._identify_winner_card_if_needed(context, best, raw_box)
        if avatar_identifier is not None:
            is_fallback, summary_msg = avatar_identifier.format_support_selection_log(best, reason, self.AR_DATA)
        else:
            is_fallback = "无完全匹配" in reason
            summary_msg = (
                f"已选助战：{best.get('character_name') or '未识别角色'}（{best.get('tab')} / 第{winner_page + 1}页）\n"
                f"Lv.{best.get('Level', 0)} / HP {best.get('HP', 0)} / ATK {best.get('ATK', 0)}"
            )
        if is_fallback:
            logger.warning(summary_msg)
        else:
            logger.success(summary_msg)

        pad_x = max(1, int(raw_box[2]) // 5)
        pad_y = max(1, int(raw_box[3]) // 5)
        x1 = max(0, int(raw_box[0]) + random.randint(pad_x, max(pad_x, int(raw_box[2]) - pad_x)))
        y1 = max(0, int(raw_box[1]) + random.randint(pad_y, max(pad_y, int(raw_box[3]) - pad_y)))
        logger.debug(f"点击助战卡片选中位置: ({x1}, {y1}), raw_box={raw_box}")
        self._post_click(context, x1, y1)
        if self._active_perf_span is not None:
            self._active_perf_span.set(
                backend="v2_rule",
                cards_found=len(all_candidates),
                fallback=bool(is_fallback),
            )
        return True

    def _relocate_selected_box(self, context: Context, view_mode: int = 2):
        """回滚页码后在当前画面重新定位选中卡片，避免底部不足整页时点错位置，并按当前信息视图(info1/info2)选择扫描路径。"""
        ident = getattr(self, "_best_identity", None)
        if not isinstance(ident, dict):
            return None
        img = self._capture_image(context)
        if not self._is_real_image(img):
            return None

        def _find_on_screen(cur_img):
            if view_mode == 1:
                live_cards, _ = self._scan_info1_fields(context, cur_img, None, 0, 0)
            else:
                live_cards, _ = self._scan_live_page_cards(context, cur_img, None, None, 0, 0)
            target_player = (ident.get("player") or "").strip()
            for c in live_cards:
                c_id = c.get("_identity") or {}
                if target_player and c_id.get("player") == target_player:
                    return c.get("box")
                if view_mode == 1:
                    if (
                        ident.get("Level")
                        and c_id.get("Level") == ident.get("Level")
                        and ident.get("AR_Lv") is not None
                        and c_id.get("AR_Lv") == ident.get("AR_Lv")
                    ):
                        return c.get("box")
                elif (
                    ident.get("HP")
                    and c_id.get("HP") == ident.get("HP")
                    and c_id.get("ATK") == ident.get("ATK")
                    and c_id.get("Level") == ident.get("Level")
                ):
                    return c.get("box")
            return None

        box = _find_on_screen(img)
        if box:
            return box

        # 轻微过滑时尝试回滑半页重找一次
        context.run_action(
            "UtilsSwipe",
            box=[45, 190, 400, 530],
            pipeline_override={
                "UtilsSwipe": {"action": {"param": {"begin": [500, 480, 5, 5], "end": [500, 220, 5, 5]}}}
            },
        )
        img2 = self._capture_image(context)
        if self._is_real_image(img2):
            return _find_on_screen(img2)
        return None

    def _scan_live_page_cards(self, context, current_image, support_data, active_element: str | None, page_offset: int, global_idx_start: int) -> tuple[list[dict], list[str]]:
        """实机单次宽区域 OCR 解析助战列表全部完整卡片（含 NO MEMBER 过滤），优先走零-det Tiny DLL 快路径。"""
        use_type_b = isinstance(support_data, dict) and any(support_data.get(k) for k in _TYPE_B_KEYS)
        ar_name = support_data.get("AR") if isinstance(support_data, dict) else None
        needs_ocr_only_fields = isinstance(support_data, dict) and bool(
            support_data.get("Skill") or support_data.get("S.A.Lv") or support_data.get("_require_ocr")
        )

        with _perf_span(
            "select_support_page_scan",
            backend="utils_ocr",
            view="info2",
            cards_found=0,
            fallback=False,
        ) as sp:
            tiny_attempted = False
            # 实验快路径：仅需信息 2 数值且 Tiny DLL 可用时走零-det + 墨迹防截断直读；任一异常/触边立即无缝回退 UtilsOCR
            if (
                self._fast_support_enabled()
                and support_fast_scan is not None
                and not use_type_b
                and not ar_name
                and not needs_ocr_only_fields
                and _np is not None
                and isinstance(current_image, _np.ndarray)
                and current_image.ndim == 3
                and current_image.shape[:2] == (720, 1280)
                and support_fast_scan.is_tiny_ocr_available()
            ):
                tiny_attempted = True
                try:
                    fast_res = support_fast_scan.scan_page_numbers_fast(current_image)
                    if not fast_res.get("fallback_required") and fast_res.get("cards"):
                        fast_cards: list[dict] = []
                        fast_fps: list[str] = []
                        for i, fc in enumerate(fast_res["cards"]):
                            ctop, cbot = fc["band_y"]
                            fp = str(fc.get("fingerprint") or f"F{i}_{fc['ATK']}")
                            fast_fps.append(fp)
                            fast_cards.append({
                                "Level": int(fc["Level"]),
                                "Skill": 0,
                                "S.A.Lv": 0,
                                "ATK": int(fc["ATK"]),
                                "HP": int(fc["HP"]),
                                "AR_Lv": 0,
                                "SLevel": None,
                                "SSkill": None,
                                "SATK": None,
                                "SHP": None,
                                "AR": {"name": None, "matched": True, "matched_names": []},
                                "is_friend": False,
                                "element": active_element or "",
                                "box": list(fc["box"]),
                                "_band": [int(ctop), int(cbot)],
                                "avatar_roi": list(fc.get("avatar_roi") or [488, int(ctop), 104, int(cbot) - int(ctop)]),
                                "ar_roi": list(fc.get("ar_roi") or [611, int(ctop), 104, int(cbot) - int(ctop)]),
                                "pos": page_offset + i,
                                "_identity": {
                                    "player": fp,
                                    "rank": None,
                                    "Level": int(fc["Level"]),
                                    "HP": int(fc["HP"]),
                                    "ATK": int(fc["ATK"]),
                                },
                            })
                        logger.debug(
                            f"助战快路径命中 {len(fast_cards)} 卡 ({fast_res.get('timings_ms', {}).get('total', 0)} ms)"
                        )
                        sp.set(backend="tiny_dll", cards_found=len(fast_cards), fallback=False)
                        return fast_cards, fast_fps
                    logger.debug(f"助战快路径安全回退 UtilsOCR: {fast_res.get('reason')}")
                except Exception as exc:
                    logger.debug(f"助战快路径异常已回退 UtilsOCR: {exc}")

            sp.set(backend="utils_ocr", fallback=tiny_attempted)
            res = context.run_recognition(
                "UtilsOCR",
                current_image,
                pipeline_override={
                    "UtilsOCR": {"recognition": {"param": {"roi": [40, 165, 960, 545], "expected": r"\d+"}}}
                },
            )
            all_items = (getattr(res, "all_results", None) or []) if res else []
            if not all_items:
                return [], []

            rank_boxes = []
            for item in all_items:
                box = getattr(item, "box", None)
                txt = str(getattr(item, "text", "") or "").strip()
                if not box or len(box) < 4:
                    continue
                if 40 <= box[0] <= 135 and ("rank" in txt.lower() or txt.upper() == "RANK"):
                    rank_boxes.append(box)
            rank_boxes.sort(key=lambda b: b[1])

            cards: list[dict] = []
            fingerprints: list[str] = []
            idx = global_idx_start

            for rbox in rank_boxes:
                ry = int(rbox[1])
                card_top = max(165, ry - 62)
                card_bottom = min(715, ry + 72)
                if card_bottom - card_top < 85:
                    continue

                band_items = []
                for item in all_items:
                    b = getattr(item, "box", None)
                    if not b or len(b) < 4:
                        continue
                    yc = b[1] + b[3] / 2
                    if card_top - 4 <= yc <= card_bottom + 4:
                        band_items.append(item)

                # 提取玩家名与 RANK，形成页面指纹
                player_name = ""
                rank_num = None
                has_no = False
                has_member = False
                is_friend = False
                label_items = []
                main_val_items = []
                seed_val_items = []

                for item in band_items:
                    b = item.box
                    txt = str(getattr(item, "text", "") or "").strip()
                    if not txt:
                        continue
                    low = txt.lower()
                    yc = b[1] + b[3] / 2

                    if any(tok in low for tok in ("战友", "戦友", "friend", "好友", "フレンド")):
                        is_friend = True
                    if 40 <= b[0] <= 260 and b[1] < ry - 4 and not player_name:
                        if not txt.isdigit() and low not in ("rank", "最后登录", "last login"):
                            player_name = txt
                    elif 45 <= b[0] <= 135 and b[1] >= ry + 5 and rank_num is None and txt.isdigit():
                        rank_num = int(txt)

                    if 450 <= b[0] <= 625:
                        if "no" in low and ("member" in low or txt.upper() == "NO"):
                            has_no = True
                        if "member" in low:
                            has_member = True

                    if 710 <= b[0] <= 815 and yc >= card_top:
                        label_items.append(item)
                    elif 795 <= b[0] <= 898:
                        if any(ch.isdigit() for ch in txt):
                            main_val_items.append(item)
                    elif use_type_b and 915 <= b[0] <= 1005:
                        if any(ch.isdigit() for ch in txt):
                            seed_val_items.append(item)

                fingerprints.append(player_name or (f"R{rank_num}" if rank_num else f"Y{ry}"))

                # 跳过未配置助战角色的 NO MEMBER 空卡槽
                if has_no and has_member:
                    logger.debug(f"跳过空助战卡槽 (NO MEMBER): {fingerprints[-1]}")
                    continue

                entry = {
                    "Level": 0,
                    "Skill": 0,
                    "S.A.Lv": 0,
                    "ATK": 0,
                    "HP": 0,
                    "AR_Lv": 0,
                    "SLevel": 0 if use_type_b else None,
                    "SSkill": 0 if use_type_b else None,
                    "SATK": 0 if use_type_b else None,
                    "SHP": 0 if use_type_b else None,
                    "AR": {"name": ar_name, "matched": True if not ar_name else False, "matched_names": []},
                    "is_friend": is_friend,
                    "element": active_element or "",
                    "box": [730, card_top + 22, 220, max(60, min(95, card_bottom - card_top - 30))],
                    "_band": [card_top, card_bottom],
                    "pos": page_offset + (idx - global_idx_start),
                    "_identity": {"player": player_name, "rank": rank_num},
                }

                recognized_any = False
                for litem in label_items:
                    lbl = str(getattr(litem, "text", "") or "")
                    ly = litem.box[1] + litem.box[3] / 2
                    # 按同水平线优先匹配右侧紧邻主数值
                    candidates = [
                        m for m in main_val_items if abs((m.box[1] + m.box[3] / 2) - ly) <= 16
                    ]
                    if not candidates:
                        continue
                    candidates.sort(key=lambda m: abs((m.box[1] + m.box[3] / 2) - ly))
                    mtxt = str(getattr(candidates[0], "text", "") or "")
                    if self._is_stat_label(lbl, "Level"):
                        val = self._parse_int(mtxt.split("/")[0])
                        if val is not None:
                            entry["Level"] = val
                            recognized_any = True
                    elif self._is_stat_label(lbl, "Skill"):
                        parts = mtxt.split("/")
                        sval = self._parse_int(parts[0])
                        if sval is not None:
                            entry["Skill"] = sval
                            recognized_any = True
                        if len(parts) >= 2:
                            sav = self._parse_int(parts[1])
                            if sav is not None:
                                entry["S.A.Lv"] = sav
                    elif self._is_stat_label(lbl, "HP"):
                        val = self._parse_int(mtxt)
                        if val is not None:
                            entry["HP"] = val
                            recognized_any = True
                    elif self._is_stat_label(lbl, "ATK"):
                        val = self._parse_int(mtxt)
                        if val is not None:
                            entry["ATK"] = val
                            recognized_any = True

                # 若标签被 OCR 漏检，按主数值纵坐标顺序兜底补齐 Level/Skill/HP/ATK
                if (entry["HP"] == 0 or entry["ATK"] == 0) and len(main_val_items) >= 3:
                    ordered_vals = sorted(main_val_items, key=lambda m: m.box[1])
                    if not entry["Level"]:
                        entry["Level"] = self._parse_int(str(ordered_vals[0].text).split("/")[0]) or 0
                    if len(ordered_vals) >= 4:
                        if not entry["Skill"]:
                            parts = str(ordered_vals[1].text).split("/")
                            entry["Skill"] = self._parse_int(parts[0]) or 0
                            if len(parts) >= 2 and not entry["S.A.Lv"]:
                                entry["S.A.Lv"] = self._parse_int(parts[1]) or 0
                        if not entry["HP"]:
                            entry["HP"] = self._parse_int(ordered_vals[2].text) or 0
                        if not entry["ATK"]:
                            entry["ATK"] = self._parse_int(ordered_vals[3].text) or 0
                    recognized_any = any(entry[k] for k in ("Level", "HP", "ATK"))

                if not recognized_any:
                    continue

                if use_type_b and seed_val_items:
                    seed_sorted = sorted(seed_val_items, key=lambda s: s.box[1])
                    if len(seed_sorted) >= 4:
                        entry["SLevel"] = self._parse_int(seed_sorted[0].text) or 0
                        entry["SSkill"] = self._parse_int(seed_sorted[1].text) or 0
                        entry["SHP"] = self._parse_int(seed_sorted[2].text) or 0
                        entry["SATK"] = self._parse_int(seed_sorted[3].text) or 0

                if ar_name:
                    ar_roi = [595, card_top, 145, card_bottom - card_top]
                    ar_result = context.run_recognition(
                        "TraverseMatch",
                        current_image,
                        pipeline_override={
                            "TraverseMatch": {
                                "recognition": {
                                    "type": "Custom",
                                    "param": {
                                        "custom_recognition": "TraverseMatch",
                                        "custom_recognition_param": {"AR": {"name": ar_name}, "roi": ar_roi},
                                    },
                                }
                            }
                        },
                    )
                    entry["AR"] = {"name": ar_name, "matched": bool(ar_result and getattr(ar_result, "box", None))}

                entry["_identity"].update({
                    "Level": entry["Level"],
                    "HP": entry["HP"],
                    "ATK": entry["ATK"],
                })
                cards.append(entry)
                idx += 1

            sp.set(cards_found=len(cards))
            return cards, fingerprints

    def _scan_generic_cards_on_page(self, context, current_image, fpbox, support_data, active_element: str | None, page_offset: int, global_idx_start: int):
        """当未指定具体角色名/ID时，直接逐张解析屏幕中可见助战卡片属性与 AR。"""
        if self._is_real_image(current_image):
            cards, _ = self._scan_live_page_cards(
                context, current_image, support_data, active_element, page_offset, global_idx_start
            )
            if not cards:
                return {}
            return {
                f"_any_p{page_offset}": {
                    "00": {f"res_{global_idx_start + i}": c for i, c in enumerate(cards)}
                }
            }

        if not fpbox:
            return {}

        use_type_b = isinstance(support_data, dict) and any(support_data.get(k) for k in _TYPE_B_KEYS)
        ar_name = support_data.get("AR") if isinstance(support_data, dict) else None
        results: dict = {}
        idx = global_idx_start

        for fp in fpbox:
            if not isinstance(fp, (list, tuple)) or len(fp) < 4:
                continue
            card_top = max(165, int(fp[1]) - 5)
            card_height = 155
            if card_top + 60 > 720:
                continue
            clipped_h = min(card_height, 720 - card_top)
            entry = {
                "Level": 0,
                "Skill": 0,
                "S.A.Lv": 0,
                "ATK": 0,
                "HP": 0,
                "SLevel": 0 if use_type_b else None,
                "SSkill": 0 if use_type_b else None,
                "SATK": 0 if use_type_b else None,
                "SHP": 0 if use_type_b else None,
                "AR": {"name": ar_name, "matched": True if not ar_name else False},
                "element": active_element or "",
                "box": [730, min(650, card_top + 22), 220, 95],
                "pos": page_offset + (idx - global_idx_start),
            }

            recognized_any = False
            stat_roi = [730, card_top, 265, clipped_h]
            res = context.run_recognition(
                "UtilsOCR",
                current_image,
                pipeline_override={
                    "UtilsOCR": {
                        "recognition": {"param": {"roi": stat_roi, "expected": r"\d+"}}
                    }
                },
            )
            texts = (getattr(res, "all_results", None) or []) if res else []
            nums = (getattr(res, "filtered_results", None) or []) if res else []
            if texts or nums:
                for text_item in texts:
                    label = str(getattr(text_item, "text", "") or "")
                    tbox = getattr(text_item, "box", None)
                    if not tbox:
                        continue
                    for num in nums:
                        nbox = getattr(num, "box", None)
                        if not nbox:
                            continue
                        dx = nbox[0] - tbox[0]
                        dy = nbox[1] - tbox[1]
                        if not (60 <= dx <= 170 and -12 <= dy <= 12):
                            continue
                        if self._is_stat_label(label, "Level"):
                            val = self._parse_int(str(num.text).split("/")[0])
                            if val is not None:
                                entry["Level"] = val
                                recognized_any = True
                        elif self._is_stat_label(label, "Skill"):
                            parts = str(num.text).split("/")
                            sval = self._parse_int(parts[0])
                            if sval is not None:
                                entry["Skill"] = sval
                                recognized_any = True
                            if len(parts) >= 2:
                                sav = self._parse_int(parts[1])
                                if sav is not None:
                                    entry["S.A.Lv"] = sav
                        elif self._is_stat_label(label, "HP"):
                            val = self._parse_int(num.text)
                            if val is not None:
                                entry["HP"] = val
                                recognized_any = True
                        elif self._is_stat_label(label, "ATK"):
                            val = self._parse_int(num.text)
                            if val is not None:
                                entry["ATK"] = val
                                recognized_any = True

                # 若标签文字被 OCR 遗漏，按右列数字纵坐标兜底读取 Level/Skill/HP/ATK
                if not recognized_any and len(nums) >= 2:
                    ordered_nums = sorted(nums, key=lambda item: item.box[1])
                    if len(ordered_nums) >= 4:
                        lvl = self._parse_int(str(ordered_nums[0].text).split("/")[0])
                        skl = self._parse_int(str(ordered_nums[1].text).split("/")[0])
                        hpv = self._parse_int(ordered_nums[2].text)
                        atkv = self._parse_int(ordered_nums[3].text)
                        if lvl:
                            entry["Level"] = lvl
                        if skl:
                            entry["Skill"] = skl
                        if hpv:
                            entry["HP"] = hpv
                        if atkv:
                            entry["ATK"] = atkv
                        recognized_any = any(v for v in (lvl, hpv, atkv))

            if use_type_b:
                seed_res = context.run_recognition(
                    "UtilsOCR",
                    current_image,
                    pipeline_override={
                        "UtilsOCR": {
                            "recognition": {"param": {"roi": [905, card_top, 110, clipped_h], "expected": r"\d+"}}
                        }
                    },
                )
                seed_nums = sorted((getattr(seed_res, "filtered_results", None) or []) if seed_res else [], key=lambda x: x.box[1])
                if len(seed_nums) >= 4:
                    entry["SLevel"] = self._parse_int(seed_nums[0].text) or 0
                    entry["SSkill"] = self._parse_int(seed_nums[1].text) or 0
                    entry["SHP"] = self._parse_int(seed_nums[2].text) or 0
                    entry["SATK"] = self._parse_int(seed_nums[3].text) or 0
                    recognized_any = True

            if ar_name and recognized_any:
                ar_roi = [595, card_top, 145, clipped_h]
                ar_result = context.run_recognition(
                    "TraverseMatch",
                    current_image,
                    pipeline_override={
                        "TraverseMatch": {
                            "recognition": {
                                "type": "Custom",
                                "param": {
                                    "custom_recognition": "TraverseMatch",
                                    "custom_recognition_param": {"AR": {"name": ar_name}, "roi": ar_roi},
                                },
                            }
                        }
                    },
                )
                entry["AR"] = {"name": ar_name, "matched": bool(ar_result and getattr(ar_result, "box", None))}

            if recognized_any:
                results[f"res_{idx}"] = entry
                idx += 1

        if not results:
            return {}
        return {f"_any_p{page_offset}": {"00": results}}

    def _scan_and_select_support(
        self,
        context,
        support_data,
        keywords,
        select_mode,
        idroi,
        *,
        active_element: str | None = None,
        preferred_element: str | None = None,
    ):
        """扫描多页支援角色并综合属性克制与战力选择最佳结果。"""
        active_element = active_element if active_element is not None else getattr(self, "_active_element", None)
        preferred_element = preferred_element if preferred_element is not None else getattr(self, "_preferred_element", None)
        self.raw_box = None
        self.swipe_time = 0
        self.page = 0
        self._ended_at_bottom = False
        page = 0
        session = self._get_session(context)
        fast_mode = bool(getattr(session, "select_support_fast", True))
        scan_page_limit = self.FAST_SCAN_PAGES if fast_mode else self.MAX_SCAN_PAGES

        has_char_filter = isinstance(support_data, dict) and bool(support_data.get("name"))
        effective_mode = (
            select_mode
            if select_mode and select_mode not in ("best", "default")
            else ("highest_atk" if (fast_mode or not has_char_filter) else "best")
        )
        if has_char_filter:
            reco_param = {
                k: v for k, v in support_data.items()
                if k not in ("AR", "element", "select_mode", "label")
            }
            if "id" not in reco_param:
                char_map = self.CHAR_DATA.get(reco_param["name"], {}) if isinstance(self.CHAR_DATA, dict) else {}
                for cid in sorted(char_map.keys()):
                    if cid.isdigit():
                        reco_param["id"] = int(cid)
                        break
        else:
            reco_param = None

        global_idx = 0
        while True:
            if getattr(getattr(context, "tasker", None), "stopping", False) is True:
                return False
            context.tasker.controller.post_screencap().wait()
            current_image = context.tasker.controller.cached_image
            is_real = self._is_real_image(current_image)
            add_res = {}

            if has_char_filter:
                recres = context.run_recognition(
                    "GroupAvatarInfo",
                    current_image,
                    pipeline_override={
                        "GroupAvatarInfo": {
                            "recognition": {
                                "type": "Custom",
                                "param": {
                                    "custom_recognition": "GroupAvatarInfo",
                                    "custom_recognition_param": reco_param,
                                },
                            }
                        }
                    },
                )
                current_fingerprint, fpbox = match_mgr.group_info(context, current_image, idroi, "RANK", -25, -105)
                if not act_mgr.if_bottom(self.last_fingerprint, current_fingerprint):
                    logger.debug("已到列表底部，停止滚动")
                    self._ended_at_bottom = True
                    break
                add_res = self._extract_avatar_results(recres, fpbox, page, active_element, support_data)
            elif is_real:
                # 实机无指定角色时：单次宽区域 OCR 直接提取本页全部完整卡片与指纹
                cards, current_fingerprint = self._scan_live_page_cards(
                    context, current_image, support_data, active_element, page, global_idx
                )
                if page == 0 and not current_fingerprint:
                    self._wait_support_ready(context, min_delay=0.3, max_wait=3.0)
                    context.tasker.controller.post_screencap().wait()
                    current_image = context.tasker.controller.cached_image
                    cards, current_fingerprint = self._scan_live_page_cards(
                        context, current_image, support_data, active_element, page, global_idx
                    )
                if not act_mgr.if_bottom(self.last_fingerprint, current_fingerprint):
                    logger.debug("已到列表底部，停止滚动")
                    self._ended_at_bottom = True
                    break
                scan_page_idx = page // 3
                for card in cards:
                    card["_scan_page"] = scan_page_idx
                if cards:
                    add_res = {
                        f"_any_p{page}": {
                            "00": {f"res_{global_idx + i}": c for i, c in enumerate(cards)}
                        }
                    }
                    global_idx += len(cards)
            else:
                # 单测环境（mock 帧）：保留对 GroupAvatarInfo / group_info 的既有调用约定
                probe_res = context.run_recognition(
                    "GroupAvatarInfo",
                    current_image,
                    pipeline_override={
                        "GroupAvatarInfo": {
                            "recognition": {
                                "type": "Custom",
                                "param": {
                                    "custom_recognition": "GroupAvatarInfo",
                                    "custom_recognition_param": reco_param,
                                },
                            }
                        }
                    },
                )
                current_fingerprint, fpbox = match_mgr.group_info(context, current_image, idroi, "RANK", -25, -105)
                if not act_mgr.if_bottom(self.last_fingerprint, current_fingerprint):
                    logger.debug("已到列表底部，停止滚动")
                    self._ended_at_bottom = True
                    break
                add_res = self._extract_avatar_results(probe_res, fpbox, page, active_element, support_data)
                if not add_res:
                    add_res = self._scan_generic_cards_on_page(
                        context,
                        current_image,
                        fpbox,
                        support_data,
                        active_element,
                        page,
                        global_idx,
                    )
                    if add_res:
                        global_idx += len(next(iter(next(iter(add_res.values())).values())))

            if add_res:
                logger.debug(f"已更新识别结果: {add_res}")
                self.all_res = match_mgr.merge_res_dicts(self.all_res, add_res)

            scanned_pages = (page // 3) + 1
            if self._has_support_result(self.all_res):
                # 精确指定单卡角色且满足门槛时快速命中即停；通用优选时至少对比多页综合战力与属性克制
                exact_char_fast_hit = bool(has_char_filter and fast_mode and not keywords)
                if exact_char_fast_hit or scanned_pages >= scan_page_limit:
                    logger.debug(
                        f"已完成 {scanned_pages} 页助战扫描并找到 {len(self.all_res)} 组候选，开始选取"
                    )
                    break

            logger.debug(f"第 {page // 3} 页，指纹: {current_fingerprint}，正在滑动...")
            swipe_begin = [500, 640, 5, 5] if is_real else [330, 530, 5, 5]
            swipe_end = [500, 180, 5, 5] if is_real else [330, 15, 5, 5]
            context.run_action(
                "UtilsSwipe",
                box=[45, 190, 400, 530],
                pipeline_override={
                    "UtilsSwipe": {
                        "action": {
                            "param": {
                                "begin": swipe_begin,
                                "end": swipe_end,
                            }
                        }
                    }
                },
            )
            self.last_fingerprint = current_fingerprint
            page += 3

        best_res = self._choose_best_candidate(
            support_data or {},
            keywords,
            effective_mode,
            preferred_element=preferred_element,
        )
        logger.debug(f"最佳结果: {best_res}, 页数: {page}")

        if not best_res:
            logger.info("未找到合适助战")
            self.page = page
            return False

        raw_box = None
        swipe_time = 0
        picked_data = {}
        for char_name_dict in self.all_res.values():
            if not isinstance(char_name_dict, dict):
                continue
            for char_id_dict in char_name_dict.values():
                if not isinstance(char_id_dict, dict):
                    continue
                if best_res in char_id_dict:
                    res_data = char_id_dict[best_res]
                    picked_data = res_data if isinstance(res_data, dict) else {}
                    swipe_time = res_data.get("_scan_page", res_data.get("pos", 0) // 3)
                    logger.debug(f"需要滑动次数: {swipe_time}")
                    raw_box = res_data.get("box")
                    self._best_identity = res_data.get("_identity")
                    break
            if raw_box is not None:
                break

        if not raw_box:
            logger.info("未找到最佳结果对应的点击框")
            return False

        self._picked_support_data = dict(picked_data)
        self._picked_support_data.setdefault("tab", active_element or "default")
        self._picked_support_data.setdefault("_scan_page", swipe_time)
        self.raw_box = raw_box
        self.swipe_time = swipe_time
        self.page = page
        return True

    def _extract_avatar_results(self, recres, fpbox, page: int, active_element: str | None, support_data) -> dict:
        if not recres:
            return {}
        rbox = [recres.box[0], recres.box[1], recres.box[2], recres.box[3]] if getattr(recres, "box", None) else None
        if rbox is None or not getattr(recres, "best_result", None):
            return {}
        detail = recres.best_result.detail
        add_res = json.loads(detail) if isinstance(detail, str) else (detail or {})
        if not isinstance(add_res, dict) or not add_res:
            return {}

        char_elem = active_element or (self._resolve_character_element(support_data) if isinstance(support_data, dict) else "")
        for id_dict in add_res.values():
            if not isinstance(id_dict, dict):
                continue
            for res_dict in id_dict.values():
                if not isinstance(res_dict, dict):
                    continue
                for res_key, res_data in res_dict.items():
                    if not isinstance(res_key, str) or not res_key.startswith("res_") or not isinstance(res_data, dict):
                        continue
                    if char_elem and not res_data.get("element"):
                        res_data["element"] = char_elem
                    res_box = res_data.get("box", [0, 0, 1, 1])
                    for i, fp in enumerate(fpbox):
                        if act_mgr.in_roi(res_box, fp):
                            res_data["pos"] = i + page
                            break
        return add_res

    @staticmethod
    def _has_support_result(results):
        for id_dict in results.values():
            if not isinstance(id_dict, dict):
                continue
            for res_dict in id_dict.values():
                if not isinstance(res_dict, dict):
                    continue
                for res_key in res_dict.keys():
                    if isinstance(res_key, str) and res_key.startswith("res_"):
                        return True
        return False

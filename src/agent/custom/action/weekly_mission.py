from maa.custom_recognition import CustomRecognition
from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.context import Context
from datetime import datetime
from utils import logger, data_io, timeout_mgr, act_mgr, info_share, ActionContext

try:
    from utils.resource_repo import WEEKLY_MISSION_TEMPLATES
except (ImportError, ModuleNotFoundError):
    WEEKLY_MISSION_TEMPLATES = {
        "cn": {
            "显示支援者组队画面": {"current": 0, "target": 1, "completed": False},
            "完成攻略3次地城": {"current": 0, "target": 3, "completed": False},
            "累计消耗100点体力": {"current": 0, "target": 100, "completed": False},
            "累计消耗300点体力": {"current": 0, "target": 300, "completed": False},
            "累计消耗450点体力": {"current": 0, "target": 450, "completed": False},
            "累计打倒60个敌人": {"current": 0, "target": 60, "completed": False},
            "累计打倒100个敌人": {"current": 0, "target": 100, "completed": False},
            "完成5次任务": {"current": 0, "target": 5, "completed": False},
            "完成10次任务": {"current": 0, "target": 10, "completed": False},
            "完成每周任务9个": {"current": 0, "target": 9, "completed": False},
        },
        "jp": {
            "サポート編成画面を表示する": {"current": 0, "target": 1, "completed": False},
            "ダンジョンを3回クリアする": {"current": 0, "target": 3, "completed": False},
            "スタミナを累計100消費する": {"current": 0, "target": 100, "completed": False},
            "スタミナを累計300消費する": {"current": 0, "target": 300, "completed": False},
            "スタミナを累計450消費する": {"current": 0, "target": 450, "completed": False},
            "エネミーを累計60体倒す": {"current": 0, "target": 60, "completed": False},
            "エネミーを累計100体倒す": {"current": 0, "target": 100, "completed": False},
            "クエストを5回クリアする": {"current": 0, "target": 5, "completed": False},
            "クエストを10回クリアする": {"current": 0, "target": 10, "completed": False},
            "ウィークリーミッションを9個クリアする": {"current": 0, "target": 9, "completed": False},
        },
        "tw": {
            "顯示協助者編組畫面": {"current": 0, "target": 1, "completed": False},
            "完成攻略3次地城": {"current": 0, "target": 3, "completed": False},
            "累計消費100點體力": {"current": 0, "target": 100, "completed": False},
            "累計消費300點體力": {"current": 0, "target": 300, "completed": False},
            "累計消費450點體力": {"current": 0, "target": 450, "completed": False},
            "累計打倒60個敵人": {"current": 0, "target": 60, "completed": False},
            "累計打倒100個敵人": {"current": 0, "target": 100, "completed": False},
            "完成5次任務": {"current": 0, "target": 5, "completed": False},
            "完成10次任務": {"current": 0, "target": 10, "completed": False},
            "完成每周任務9個": {"current": 0, "target": 9, "completed": False},
        },
        "en": {
            "Display the Change Support Member screen.": {"current": 0, "target": 1, "completed": False},
            "Clear 3 dungeon quests": {"current": 0, "target": 3, "completed": False},
            "Use 100 stamina points": {"current": 0, "target": 100, "completed": False},
            "Use 300 stamina points": {"current": 0, "target": 300, "completed": False},
            "Use 450 stamina points": {"current": 0, "target": 450, "completed": False},
            "Defeat 60 enemies": {"current": 0, "target": 60, "completed": False},
            "Defeat 100 enemies": {"current": 0, "target": 100, "completed": False},
            "Clear 5 quests": {"current": 0, "target": 5, "completed": False},
            "Clear 10 quests": {"current": 0, "target": 10, "completed": False},
            "Clear 9 weekly missions": {"current": 0, "target": 9, "completed": False},
        },
    }
from copy import deepcopy
import re
import time

@AgentServer.custom_action("WeeklyMission")
class WeeklyMission(CustomAction):
    def __init__(self):
        super().__init__()
        self.NUM_X_RANGE = 200
        self.NUM_Y_RANGE = 56
        self.COMPELETED_X_RANGE = 300
        self.COMPELETED_Y_RANGE = 60
        self.MISSION_ROI = [516,172,586,450]
        self.CN_MISSION = WEEKLY_MISSION_TEMPLATES["cn"]
        self.JP_MISSION = WEEKLY_MISSION_TEMPLATES["jp"]
        self.TW_MISSION = WEEKLY_MISSION_TEMPLATES["tw"]
        self.EN_MISSION = WEEKLY_MISSION_TEMPLATES["en"]
        self.last_fingerprint = []
        self.last_scan_index = -1
        self.last_info_scan_index = -1

    @staticmethod
    def _normalize_ocr_text(text: str) -> str:
        if text is None:
            return ""
        return str(text).strip().strip('"').strip("'").replace(" ", "")

    @staticmethod
    def _is_mission_entry(value) -> bool:
        return (
            isinstance(value, dict)
            and {"current", "target", "completed"}.issubset(value.keys())
        )

    def _filter_mission_data(self, state: dict) -> dict:
        if not isinstance(state, dict):
            return {}
        return {
            mission: progress
            for mission, progress in state.items()
            if self._is_mission_entry(progress)
        }

    def _load_mission_data(self) -> dict:
        return self._filter_mission_data(
            data_io.read_app_state("weekly_missions", {})
        )

    def _extract_progress(self, text: str):
        normalized = self._normalize_ocr_text(text).replace("／", "/")
        if "/" not in normalized:
            return None
        numbers = re.findall(r"\d+", normalized)
        if len(numbers) < 2:
            return None
        return int(numbers[0]), int(numbers[1])

    def _pick_mission_info(self, mission_item, ocr_results):
        mission_x, mission_y = mission_item.box[0], mission_item.box[1]
        best_progress = None
        best_cost = None

        for info in ocr_results:
            if info is mission_item:
                continue

            info_text = self._normalize_ocr_text(info.text)
            if not info_text:
                continue
            if info_text in ["進行度", "进行度"]:
                continue
            if "期限" in info_text or "小时" in info_text or "分鐘" in info_text or "分钟" in info_text:
                continue

            dx = info.box[0] - mission_x
            dy = info.box[1] - mission_y
            if not (50 <= dx <= 420 and -20 <= dy <= 140):
                continue

            progress = self._extract_progress(info_text)
            if not progress:
                continue

            cost = abs(dx - 180) + abs(dy - 55) * 4
            if best_cost is None or cost < best_cost:
                best_cost = cost
                best_progress = progress

        if best_progress is not None:
            return best_progress
        return None

    @staticmethod
    def _session(context: Context):
        resolver = getattr(info_share, "session_for", None)
        return resolver(context) if callable(resolver) else info_share

    def _detect_screen_lang(self, context, ignore):
        session = self._session(context)
        cached = getattr(session, "current_lang", "")
        if cached in ("jp", "cn", "tw", "en"):
            return cached
        return act_mgr.detect_lang(context, [481, 19, 777, 613], ignore)

    def _catch_mission_data(self, context):
        saved = deepcopy(self._load_mission_data())
        session = self._session(context)
        language = self._detect_screen_lang(context, session.IGNORE_LIST)
        templates = {"cn": self.CN_MISSION, "jp": self.JP_MISSION,
                     "tw": self.TW_MISSION, "en": self.EN_MISSION}
        if language not in templates:
            logger.error("无法确定周任务界面语言")
            return None

        mission_data = deepcopy(templates[language])
        state_language = act_mgr.detect_lang(
            context, [0, 0, 0, 0], compare_list=list(saved)
        ) if saved else ""
        # 四种模板按相同任务顺序定义；切换语言时保留已有进度，不改变界面语言。
        if state_language in templates:
            for old_key, new_key in zip(templates[state_language], mission_data):
                if old_key in saved:
                    mission_data[new_key] = deepcopy(saved[old_key])
        else:
            for key in mission_data.keys() & saved.keys():
                mission_data[key] = deepcopy(saved[key])

        last_fingerprint = None
        empty_attempts = 0
        for _ in range(30):
            if context.tasker.stopping:
                return None
            context.tasker.controller.post_screencap().wait()
            current_image = context.tasker.controller.cached_image
            mission_res = context.run_recognition(
                "UtilsOCR", current_image,
                pipeline_override={"UtilsOCR": {"recognition": {"param": {
                    "roi": self.MISSION_ROI, "order_by": "Vertical"
                }}}},
            )
            ocr_results = list(mission_res.all_results) if mission_res is not None else []
            current_fingerprint = []
            for mission in mission_data:
                matched_items = [res for res in ocr_results
                                 if mission in self._normalize_ocr_text(res.text)]
                if not matched_items:
                    continue
                mission_item = max(matched_items, key=lambda item: item.score)
                current_fingerprint.append(mission)
                progress = self._pick_mission_info(mission_item, ocr_results)
                if progress is not None:
                    current, target = progress
                    mission_data[mission].update(current=current, target=target,
                                                 completed=current >= target)

            if not current_fingerprint:
                empty_attempts += 1
                if empty_attempts >= 3:
                    logger.error("周任务连续识别为空，保留原有记录")
                    return None
                if not ActionContext.sleep_probe(context, empty_attempts - 1):
                    return None
                continue
            empty_attempts = 0
            if current_fingerprint == last_fingerprint:
                # 未扫描到的任务保持旧值。只有明确的完成进度或 AllCompleted 节点
                # 才能写入完成，空 OCR、漏页和滚动停滞都不是完成证据。
                support_key = next(iter(mission_data))
                self._session(context).show_support = bool(mission_data[support_key]["completed"])
                return mission_data

            last_fingerprint = current_fingerprint
            result = context.run_action(
                "UtilsSwipe", box=self.MISSION_ROI,
                pipeline_override={"UtilsSwipe": {"action": {"param": {
                    "begin": [770, 577, 50, 10], "end": [770, 93, 50, 10],
                    "duration": 500, "end_hold": 500
                }}}},
            )
            if result is None or not result.success:
                logger.error("周任务滚动失败，保留原有记录")
                return None
            if not ActionContext.sleep_probe(context, 0):
                return None

        logger.error("周任务扫描超过次数限制，保留原有记录")
        return None

    def _reset_mission_data(self, context):
        session = self._session(context)
        lang = self._detect_screen_lang(context, session.IGNORE_LIST)
        mission_data = resource_repo_tpl = WEEKLY_MISSION_TEMPLATES.get(lang)
        if mission_data is None:
            logger.error("无法确定周任务界面语言")
            return None
        return deepcopy(resource_repo_tpl)

    def _set_to_completed(self, context):
        session = self._session(context)
        lang = self._detect_screen_lang(context, session.IGNORE_LIST)
        mission_data = WEEKLY_MISSION_TEMPLATES.get(lang)
        if mission_data is None:
            logger.error("无法确定周任务界面语言")
            return None
        mission_data = deepcopy(mission_data)
        for mission in mission_data.keys():
            mission_data[mission]["completed"] = True
            mission_data[mission]["current"] = mission_data[mission]["target"]
        session.show_support = True
        return mission_data

    @staticmethod
    def _resolve_mode(argv: CustomAction.RunArg) -> str:
        raw = getattr(argv, "custom_action_param", "")
        if isinstance(raw, str) and raw.strip():
            try:
                parsed = json.loads(raw)
                if isinstance(parsed, dict) and parsed.get("mode"):
                    return str(parsed["mode"])
            except Exception:
                pass
        if argv.node_name == "CheckWeeklyMissions.Record":
            return "record"
        if argv.node_name == "CheckWeeklyMissions.AllCompleted":
            return "all_completed"
        return ""

    def run(
        self,
        context: Context,
        argv: CustomAction.RunArg,
    ) -> bool:
        try:
            if timeout_mgr.check_timeout(argv.node_name):
                return False

            mode = self._resolve_mode(argv)
            if mode == "record":
                mission_data = self._catch_mission_data(context)
                if mission_data is None:
                    return False
                if data_io.write_app_state("weekly_missions", mission_data):
                    return True
                logger.info("写入任务数据到文件失败")
                return False

            if mode == "all_completed":
                mission_data = self._set_to_completed(context)
                if mission_data is None:
                    return False
                return data_io.write_app_state("weekly_missions", mission_data)

            return True
        finally:
            timeout_mgr.stop_monitoring(argv.node_name)
        

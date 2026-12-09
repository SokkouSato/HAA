from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.context import Context
import random
import json
import time
from utils import logger, timeout_mgr, match_mgr, act_mgr, data_io, proj_path, info_share, ActionContext

try:
    from utils.resource_repo import CONFIRM_BACK_MARKERS
except (ImportError, ModuleNotFoundError):
    CONFIRM_BACK_MARKERS = {
        "jp": ["OK", "戻る"],
        "cn": ["确定", "返回"],
        "tw": ["OK", "返回"],
        "en": ["OK", "Back"],
    }


@AgentServer.custom_action("CombatDrink")
class CombatDrink(CustomAction):
    def __init__(self):
        super().__init__()
        self.all_res = {}
        self.last_fingerprint = []
        self.DATA_PATH = proj_path.AUTO_COMBAT_DIR
        self.IGNORE_LIST = info_share.IGNORE_LIST
        self.DRINK_ITEMS = {"All": "apRecoveryAll.png", 
                            "Half": "apRecoveryHalf.png", 
                            "Mini": "apRecoveryMini.png"
                            }
        self._active_context = None

    def _session(self, context=None):
        resolver = getattr(info_share, "session_for", None)
        return resolver(context) if callable(resolver) else info_share

    @property
    def drink_times(self):
        return self._session(self._active_context).drink_times

    def _record_use(self, item, context=None):
        drinks = self._session(context or self._active_context).drink_times
        drinks[item] = drinks.get(item, 0) + 1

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

    def drink(self, context, item, drink_limit, markers):
        if drink_limit.get(item, 0) <= self.drink_times[item]:
            logger.info(f"{item} 已达到使用上限")
            return False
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
        if not self._click(context, itemin.best_result.box):
            return False

        # DP 的入口点击可能直接消耗药剂；请求已发出即占用额度，后续无法确认
        # 成功时也不能再次发出同一次额度的请求。AP 在确认消耗时记账。
        if item == "Ranpoil":
            self._record_use(item)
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
                    self._record_use(item)
                acknowledgement = context.run_task(
                    "UtilsOCR",
                    pipeline_override={"UtilsOCR": {
                        "recognition": {"param": {"roi": [282, 348, 716, 354], "expected": markers[0]}},
                        "action": {"type": "Click"}
                    }},
                )
                if not act_mgr.task_succeeded(acknowledgement):
                    logger.error(f"{item} 已提交使用请求，但恢复结果未确认")
                    return False
                logger.info(f"{item} 使用成功")
                return True
            if item == "Ranpoil":
                transition_hits = transition_hits + 1 if self._dp_transition_seen(context, image) else 0
                if transition_hits >= 2:
                    logger.info("DP 补给后已进入后续画面")
                    return True
            if not ActionContext.sleep_probe(context, attempt):
                return False
        logger.error(f"未能确认 {item} 恢复成功")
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
            drink_limit = json.loads(argv.custom_action_param)
            priority = drink_limit.pop("priority", ["All", "Half", "Mini", "Ranpoil"])
            if drink_limit.pop("use_once", False):
                # 周年关卡每次只需补给一次；额度从当前实际用量起算。
                drink_limit = {item: session.drink_times[item] + 1 for item in priority}
            logger.info(f"药剂使用上限: {drink_limit}")

            # 包含弹窗标题和返回按钮，不能只用道具数量所在的区域判断语言。
            lang = getattr(session, "current_lang", "")
            if lang not in CONFIRM_BACK_MARKERS:
                lang = act_mgr.detect_lang(context, [0, 0, 1070, 595], ignore=session.IGNORE_LIST)
            markers = CONFIRM_BACK_MARKERS.get(lang)
            if markers is None:
                logger.error("无法确定补给界面语言")
                return False

            for item in priority:
                if context.tasker.stopping:
                    return False
                used_before = session.drink_times[item]
                if self.drink(context, item, drink_limit, markers):
                    return True
                # 已发送消耗请求但结果未确认时，结束本次补给。
                if session.drink_times[item] > used_before:
                    return False

            is_pre_drink = argv.node_name == "Global.AutoCombat.PreDrink"
            if is_pre_drink:
                logger.error("体力/DP 不足且未配置或已用完补给道具，停止本次作战")
            else:
                logger.warning("体力/DP 已耗尽（补给次数已达上限），结束连刷并返回主页")
            context.run_task(
                "UtilsOCR",
                pipeline_override={
                    "UtilsOCR": {
                        "recognition": {
                            "param": {
                                "roi": [0,0,175,133],
                                "expected": markers[1]
                            }
                        },
                        "action":{
                            "type": "Click"
                        }
                    }
                }
            )
            if is_pre_drink and not getattr(getattr(context, "tasker", None), "stopping", False):
                try:
                    context.run_task("Global.GoBackToHomePage")
                except Exception:
                    pass
            return False
        finally:
            self._active_context = prev_ctx
            timeout_mgr.stop_monitoring(argv.node_name)

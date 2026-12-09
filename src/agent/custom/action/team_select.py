from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.context import Context
import time
import re
import json
import utils as _utils
from utils import logger, timeout_mgr, ActionContext

act_mgr = getattr(_utils, "act_mgr", None)


def _task_succeeded(result) -> bool:
    if act_mgr is not None and hasattr(act_mgr, "task_succeeded"):
        return act_mgr.task_succeeded(result)
    return result is not None and getattr(getattr(result, "status", None), "succeeded", False)


def _close_team_select(context: Context, argv: CustomAction.RunArg) -> bool:
    clicks = 0
    for attempt in range(20):
        if context.tasker.stopping or timeout_mgr.check_timeout(argv.node_name):
            return False
        capture = context.tasker.controller.post_screencap().wait()
        if not capture.status.succeeded:
            return False
        image = context.tasker.controller.cached_image
        close = context.run_recognition("Global.TeamSelectClose", image)
        if close is None:
            return False
        if close.hit:
            if clicks >= 3:
                break
            box = list(close.box)
            result = context.run_action(
                "UtilsClick",
                box,
                pipeline_override={
                    "UtilsClick": {"action": {"param": {"target": box}}}
                },
            )
            if result is None or not result.success:
                return False
            clicks += 1
        else:
            # 关闭动画期间也可能暂时看不到叉号，等底层返回按钮出现。
            back = context.run_recognition("Global.GoBackToHomePage", image)
            if back is not None and back.best_result:
                return True
        if not ActionContext.sleep_probe(context, attempt, schedule=(0.5,)):
            return False
    logger.warning("选队弹窗未关闭，停止当前流程")
    return False


@AgentServer.custom_action("CloseTeamSelect")
class CloseTeamSelect(CustomAction):
    def run(self, context: Context, argv: CustomAction.RunArg) -> bool:
        try:
            return _close_team_select(context, argv)
        finally:
            timeout_mgr.stop_monitoring(argv.node_name)


@AgentServer.custom_action("TeamSelect")
class TeamSelect(CustomAction):
    def __init__(self):
        super().__init__()

    def run(
        self,
        context: Context,
        argv: CustomAction.RunArg,
    ) -> bool:
        try:
            if timeout_mgr.check_timeout(argv.node_name):
                return False
            try:
                raw_param = json.loads(argv.custom_action_param)
            except (TypeError, ValueError):
                raw_param = None
            logger.debug(f"TeamSelect 收到参数: {raw_param}")
            try:
                param = int(raw_param) if raw_param not in (None, "", False) else 0
            except (TypeError, ValueError):
                param = 0
            if param <= 0 or param > 15:
                logger.debug("TeamSelect 缺少有效队伍编号, 直接使用当前配队")
                return True

            click_box = [0, 0, 100, 45]
            found = False
            max_attempts = 10  # 最多尝试 10 次，防止死循环
            attempt = 0

            open_res = context.run_task(
                "UtilsOCR",
                pipeline_override={
                    "UtilsOCR": {
                        "recognition": {
                            "type": "OCR",
                            "param": {
                                "expected": [
                                    "^选择$", "^队伍$",
                                    "^Select$", "^Team$",
                                    "^選擇$", "^隊伍$",
                                    "^選択$", "^チーム$",
                                ],
                                # 队伍选择按钮左侧紧邻解散队伍，分别限定识别区域。
                                "roi": [302, 0, 114, 75],
                            },
                        },
                        "action": {"type": "Click"},
                    }
                },
            )
            if not _task_succeeded(open_res):
                logger.warning("打开队伍选择面板失败")
                return False

            while attempt < max_attempts:
                if context.tasker.stopping:
                    return False
                attempt += 1
                # 每次循环都重新截屏，获取最新图像
                context.tasker.controller.post_screencap().wait()
                current_image = context.tasker.controller.cached_image

                team_list = context.run_recognition(
                    "UtilsOCR",
                    current_image,
                    pipeline_override={
                        "UtilsOCR": {
                            "recognition": {
                                "param": {
                                    "roi": [55, 195, 100, 470],
                                    "expected": "\\d+",
                                }
                            }
                        }
                    },
                )

                for team in (getattr(team_list, "filtered_results", None) or []):
                    logger.info(f"尝试 {attempt}: 找到团队: {team.text}")
                    match_num = re.search(r"\d+", team.text)
                    if match_num and int(match_num.group()) == param:
                        found = True
                        click_box[0] = team.box[0] + 1000
                        click_box[1] = team.box[1] + 15
                        break

                if found and click_box[0] != 0 and click_box[1] != 0:
                    logger.info(f"找到目标团队！点击位置: {click_box}")
                    selected = context.run_action(
                        "UtilsClick",
                        click_box,
                        pipeline_override={
                            "UtilsClick": {"action": {"param": {"target": click_box}}}
                        },
                    )
                    if selected is None or not selected.success:
                        return False
                    logger.info("已点击目标团队，正在关闭")
                    return _close_team_select(context, argv)

                logger.info(f"第 {attempt} 次滑动寻找下一支队伍...")
                context.run_action(
                    "UtilsSwipe",
                    box=[55, 195, 100, 470],
                )

            logger.info(f"达到最大尝试次数 ({max_attempts})，未找到目标团队")
            return False
        finally:
            timeout_mgr.stop_monitoring(argv.node_name)

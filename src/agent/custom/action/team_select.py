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
    TEAM_LIST_ROI = [45, 185, 220, 480]
    TEAM_CLOSE_ROI = [998, 4, 277, 196]
    TEAM_BTN_ROI = [298, 0, 145, 85]
    LOADING_ROI = [9, 572, 522, 148]
    SUPPORT_RANK_ROI = [40, 165, 110, 545]

    @staticmethod
    def _is_real_image(image) -> bool:
        shape = getattr(image, "shape", None)
        return image is not None and isinstance(shape, tuple) and len(shape) >= 2

    def __init__(self):
        super().__init__()

    @staticmethod
    def _safe_go_back_home(context: Context) -> None:
        try:
            tasker = getattr(context, "tasker", None)
            if tasker is not None and getattr(tasker, "stopping", False):
                return
            run_task = getattr(context, "run_task", None)
            if callable(run_task):
                run_task("Global.GoBackToHomePage")
        except Exception:
            pass

    @classmethod
    def _is_team_modal_open(cls, context: Context):
        capture = context.tasker.controller.post_screencap().wait()
        if hasattr(capture, "status") and not getattr(capture.status, "succeeded", True):
            return False, None
        image = context.tasker.controller.cached_image

        close_res = context.run_recognition("Global.TeamSelectClose", image)
        if close_res is not None and getattr(close_res, "hit", False):
            return True, image

        # 兼容部分测试替身或未命中的单边判定：右上角关闭 X 或列表中明确存在 "Team N"
        x_res = context.run_recognition(
            "UtilsTemplateMatch",
            image,
            pipeline_override={
                "UtilsTemplateMatch": {
                    "recognition": {
                        "param": {
                            "template": "fight/team_exist.png",
                            "threshold": 0.8,
                            "roi": cls.TEAM_CLOSE_ROI,
                        }
                    }
                }
            },
        )
        if x_res is not None and (getattr(x_res, "hit", False) or getattr(x_res, "best_result", None)):
            return True, image

        row_res = context.run_recognition(
            "UtilsOCR",
            image,
            pipeline_override={
                "UtilsOCR": {
                    "recognition": {
                        "param": {
                            "roi": cls.TEAM_LIST_ROI,
                            "expected": ["Team\\s*\\d+", "TEAM\\s*\\d+"],
                        }
                    }
                }
            },
        )
        rows = getattr(row_res, "filtered_results", None) or []
        if any(re.search(r"team\s*\d+", str(getattr(r, "text", "") or ""), re.IGNORECASE) for r in rows):
            return True, image

        return False, image

    @classmethod
    def _open_team_modal(cls, context: Context) -> bool:
        already_open, image = cls._is_team_modal_open(context)
        if already_open:
            return True

        # 实机从助战列表切入编队界面时可能短暂 LOADING，先短等过渡完成再找「选择队伍」按钮
        if cls._is_real_image(image):
            for wait_idx in range(4):
                load_res = context.run_recognition(
                    "UtilsOCR",
                    image,
                    pipeline_override={
                        "UtilsOCR": {
                            "recognition": {"param": {"roi": cls.LOADING_ROI, "expected": "LOADING"}}
                        }
                    },
                )
                if not (load_res is not None and getattr(load_res, "best_result", None)):
                    break
                if not ActionContext.sleep_probe(context, wait_idx):
                    return False
                already_open, image = cls._is_team_modal_open(context)
                if already_open:
                    return True

        for click_try in range(2):
            open_res = context.run_task(
                "UtilsOCR",
                pipeline_override={
                    "UtilsOCR": {
                        "recognition": {
                            "type": "OCR",
                            "param": {
                                "expected": [
                                    "选择队伍", "队伍选择", "^选择$", "^队伍$",
                                    "Select Team", "^Select$", "^Team$",
                                    "選擇隊伍", "^選擇$", "^隊伍$",
                                    "チーム選択", "チーム", "^選択$", "^チーム$",
                                ],
                                # 队伍选择按钮位于解散队伍右侧，避免误点解散按钮。
                                "roi": cls.TEAM_BTN_ROI,
                            },
                        },
                        "action": {"type": "Click"},
                        "timeout": 8000,
                    }
                },
            )
            if not _task_succeeded(open_res):
                logger.warning(f"第 {click_try + 1} 次未识别到「选择队伍」按钮")
                if cls._is_real_image(image):
                    capture = context.tasker.controller.post_screencap().wait()
                    if not hasattr(capture, "status") or getattr(capture.status, "succeeded", True):
                        cur_img = context.tasker.controller.cached_image
                        rank_res = context.run_recognition(
                            "UtilsOCR",
                            cur_img,
                            pipeline_override={
                                "UtilsOCR": {
                                    "recognition": {"param": {"roi": cls.SUPPORT_RANK_ROI, "expected": ["RANK", "Rank"]}}
                                }
                            },
                        )
                        if rank_res is not None and (
                            getattr(rank_res, "best_result", None)
                            or getattr(rank_res, "filtered_results", None)
                        ):
                            logger.error("未能打开队伍选择面板：当前仍停留在助战选择界面")
                            return False
                if not ActionContext.sleep_probe(context, click_try, schedule=(0.35,)):
                    return False
                continue

            for poll_idx in range(5):
                if not ActionContext.sleep_probe(context, poll_idx, schedule=(0.35, 0.35, 0.4)):
                    return False
                opened, _ = cls._is_team_modal_open(context)
                if opened:
                    return True
        return False

    def run(
        self,
        context: Context,
        argv: CustomAction.RunArg,
    ) -> bool:
        try:
            if timeout_mgr.check_timeout(argv.node_name):
                self._safe_go_back_home(context)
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
                logger.debug("TeamSelect 未指定有效队伍编号, 直接使用当前队伍")
                return True

            if not self._open_team_modal(context):
                logger.error(f"选择队伍 {param} 失败：未能打开队伍选择面板")
                self._safe_go_back_home(context)
                return False

            max_attempts = 10
            seen_windows: set[tuple[int, ...]] = set()
            for attempt in range(1, max_attempts + 1):
                if context.tasker.stopping:
                    return False
                context.tasker.controller.post_screencap().wait()
                current_image = context.tasker.controller.cached_image

                team_list = context.run_recognition(
                    "UtilsOCR",
                    current_image,
                    pipeline_override={
                        "UtilsOCR": {
                            "recognition": {
                                "param": {
                                    "roi": self.TEAM_LIST_ROI,
                                    "expected": ["Team\\s*\\d+", "TEAM\\s*\\d+"],
                                }
                            }
                        }
                    },
                )

                visible_nums: list[int] = []
                target_row = None
                for team in (getattr(team_list, "filtered_results", None) or []):
                    txt = str(getattr(team, "text", "") or "").strip()
                    match_num = re.search(r"team\s*(\d+)", txt, re.IGNORECASE)
                    if not match_num:
                        continue
                    team_num = int(match_num.group(1))
                    visible_nums.append(team_num)
                    logger.info(f"尝试 {attempt}: 识别到队伍 Team {team_num}")
                    if team_num == param:
                        target_row = team
                        break

                if target_row is not None and getattr(target_row, "box", None):
                    tx = min(1180, int(target_row.box[0]) + 1000)
                    ty = int(target_row.box[1]) + max(10, int(target_row.box[3]) // 2)
                    click_box = [tx, ty, 60, 30]
                    logger.info(f"找到目标队伍 Team {param}，点击位置: {click_box}")
                    selected = context.run_action(
                        "UtilsClick",
                        click_box,
                        pipeline_override={
                            "UtilsClick": {"action": {"param": {"target": click_box}}}
                        },
                    )
                    if selected is None or not selected.success:
                        logger.error(f"选择队伍 Team {param} 失败：点击目标行无响应")
                        self._safe_go_back_home(context)
                        return False
                    closed = _close_team_select(context, argv)
                    if not closed:
                        logger.error(f"选择队伍 Team {param} 失败：关闭选队弹窗超时")
                        self._safe_go_back_home(context)
                        return False
                    logger.success(f"已切换至队伍 Team {param}")
                    return True

                # 根据当前可见队伍区间决定上滑或下滑，并明确传递 Swipe 坐标
                window_sig = tuple(sorted(set(visible_nums)))
                scroll_up = bool(visible_nums and min(visible_nums) > param)
                if window_sig and window_sig in seen_windows and len(seen_windows) >= 2:
                    logger.warning(f"队伍列表页未再变化 (可见: {list(window_sig)})，停止重复滑动")
                    break
                if window_sig:
                    seen_windows.add(window_sig)

                begin = [450, 220, 10, 10] if scroll_up else [450, 560, 10, 10]
                end = [450, 560, 10, 10] if scroll_up else [450, 220, 10, 10]
                logger.info(f"第 {attempt} 次{'上滑' if scroll_up else '下滑'}寻找队伍 Team {param}...")
                context.run_action(
                    "UtilsSwipe",
                    box=self.TEAM_LIST_ROI,
                    pipeline_override={
                        "UtilsSwipe": {
                            "action": {
                                "type": "Swipe",
                                "param": {"begin": begin, "end": end},
                            }
                        }
                    },
                )
                if not ActionContext.sleep_probe(context, 0, schedule=(0.35,)):
                    return False

            logger.error(f"选择队伍失败：未找到队伍 Team {param}（已尝试 {max_attempts} 次）")
            self._safe_go_back_home(context)
            return False
        finally:
            timeout_mgr.stop_monitoring(argv.node_name)

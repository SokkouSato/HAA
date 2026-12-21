from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.context import Context
import json
import time
from utils import logger, timeout_mgr, ActionContext


@AgentServer.custom_action("GoBack")
class GoBack(CustomAction):
    # 返回按钮严格位于左上角 [4..189, 12..100]（右侧紧邻解散队伍按钮），避免覆盖整个主页公告横幅。
    BACK_ROI = [4, 12, 185, 88]
    LOADING_ROI = [9, 572, 522, 148]
    # 与 global.json Global.HomePage 一致的底部高亮黄色「首页」图标区域（1280x720 基准）
    HOMEPAGE_ICON_ROI = (757, 604, 92, 83)
    HOMEPAGE_YELLOW_MIN_PIXELS = 100
    POST_CLICK_SETTLE_SECONDS = 0.6
    RECONFIRM_SETTLE_SECONDS = 0.25
    BLANK_TRANSITION_RECHECK_SECONDS = 0.35
    ANNOUNCEMENT_KEYWORDS = ("公告", "お知らせ", "notice", "news")

    @staticmethod
    def _is_real_image(image) -> bool:
        shape = getattr(image, "shape", None)
        return (
            image is not None
            and isinstance(shape, tuple)
            and len(shape) >= 3
            and shape[0] >= 100
            and shape[1] >= 100
        )

    @classmethod
    def _is_homepage_frame(cls, image) -> bool:
        """基于 BGR 像素快速判定是否已位于主页（底部高亮黄色「首页」图标），避免在主页误点左上角公告横幅。"""
        if not cls._is_real_image(image):
            return False
        img_h, img_w = int(image.shape[0]), int(image.shape[1])
        rx, ry, rw, rh = cls.HOMEPAGE_ICON_ROI
        x1 = max(0, int(rx * img_w / 1280))
        y1 = max(0, int(ry * img_h / 720))
        x2 = min(img_w, int((rx + rw) * img_w / 1280))
        y2 = min(img_h, int((ry + rh) * img_h / 720))
        if x2 <= x1 or y2 <= y1:
            return False
        patch = image[y1:y2, x1:x2]
        # MaaFw cached_image 为 BGR 排列；Global.HomePage 匹配高亮黄 R>=244, G>=237, B<=11
        yellow_mask = (
            (patch[:, :, 2] >= 240)
            & (patch[:, :, 1] >= 230)
            & (patch[:, :, 0] <= 20)
        )
        min_pixels = max(
            40,
            int(cls.HOMEPAGE_YELLOW_MIN_PIXELS * (img_w * img_h) / (1280 * 720)),
        )
        return int(yellow_mask.sum()) >= min_pixels

    @classmethod
    def _is_valid_back_hit(cls, back_res) -> bool:
        best = getattr(back_res, "best_result", None)
        if best is None:
            return False
        box = getattr(best, "box", None)
        if not box or len(box) < 4:
            return False
        try:
            x, y, w, h = float(box[0]), float(box[1]), float(box[2]), float(box[3])
        except (TypeError, ValueError):
            return False
        if w <= 0 or h <= 0:
            return False
        cx = x + w / 2.0
        cy = y + h / 2.0
        if not (0.0 <= cx <= 200.0 and 0.0 <= cy <= 110.0):
            return False
        text = getattr(best, "text", None)
        if isinstance(text, str) and text.strip():
            low = text.strip().lower()
            if any(kw in low for kw in cls.ANNOUNCEMENT_KEYWORDS):
                return False
        return True

    @staticmethod
    def _parse_expected(raw_param):
        if isinstance(raw_param, (list, tuple)):
            return list(raw_param)
        if not isinstance(raw_param, str):
            return "返回"
        try:
            return json.loads(raw_param)
        except (TypeError, ValueError):
            return raw_param.strip().strip('"') or "返回"

    @staticmethod
    def _sleep_stoppable(context: Context, seconds: float) -> bool:
        if getattr(getattr(context, "tasker", None), "stopping", False):
            return False
        if seconds > 0:
            time.sleep(seconds)
        return not getattr(getattr(context, "tasker", None), "stopping", False)

    def _recognize_back(self, context: Context, image, expected):
        return context.run_recognition(
            "UtilsOCR",
            image,
            pipeline_override={
                "UtilsOCR": {
                    "recognition": {
                        "param": {"roi": self.BACK_ROI, "expected": expected}
                    }
                }
            },
        )

    def _recognize_loading(self, context: Context, image):
        return context.run_recognition(
            "UtilsOCR",
            image,
            pipeline_override={
                "UtilsOCR": {
                    "recognition": {
                        "param": {"roi": self.LOADING_ROI, "expected": "LOADING"}
                    }
                }
            },
        )

    def run(
        self,
        context: Context,
        argv: CustomAction.RunArg,
    ) -> bool:
        try:
            param = self._parse_expected(argv.custom_action_param)
            clicks = 0
            probe_attempt = 0
            loading_logged = False
            blank_rechecked = False
            while clicks < 15:
                if context.tasker.stopping or timeout_mgr.check_timeout(argv.node_name):
                    return False

                context.tasker.controller.post_screencap().wait()
                current_image = context.tasker.controller.cached_image
                real_img = self._is_real_image(current_image)

                # 已到达主页时立即停止，绝不点击与返回按钮重叠的左上角「公告」横幅。
                if real_img and self._is_homepage_frame(current_image):
                    logger.success("返回主页成功")
                    return True

                # 实机画面优先检查 LOADING，避免在加载淡出期间误点残留的「返回」坐标。
                if real_img:
                    loading_res = self._recognize_loading(context, current_image)
                    if getattr(loading_res, "best_result", None):
                        if not loading_logged:
                            logger.debug("页面加载中，等待完成...")
                            loading_logged = True
                        else:
                            logger.debug("仍在加载，继续等待")
                        if not ActionContext.sleep_probe(context, probe_attempt):
                            return False
                        probe_attempt += 1
                        blank_rechecked = False
                        continue

                back_res = self._recognize_back(context, current_image, param)
                if self._is_valid_back_hit(back_res):
                    # 实机点击前做短稳态复核（防 TOCTOU）：避免截到正在淡出回主页的残帧，
                    # 经 UtilsClick pre_wait_freezes 后把过期坐标直接点到主页左上角「公告」横幅上。
                    if real_img:
                        if not self._sleep_stoppable(context, self.RECONFIRM_SETTLE_SECONDS):
                            return False
                        context.tasker.controller.post_screencap().wait()
                        confirm_image = context.tasker.controller.cached_image
                        if self._is_homepage_frame(confirm_image):
                            logger.success("返回主页成功")
                            return True
                        confirm_loading = self._recognize_loading(context, confirm_image)
                        if getattr(confirm_loading, "best_result", None):
                            if not loading_logged:
                                logger.debug("页面加载中，等待完成...")
                                loading_logged = True
                            if not ActionContext.sleep_probe(context, probe_attempt):
                                return False
                            probe_attempt += 1
                            blank_rechecked = False
                            continue
                        confirm_back = self._recognize_back(context, confirm_image, param)
                        if not self._is_valid_back_hit(confirm_back):
                            blank_rechecked = False
                            continue
                        back_res = confirm_back

                    result = context.run_action(
                        "UtilsClick",
                        back_res.best_result.box,
                        pipeline_override={
                            "UtilsClick": {
                                "action": {"param": {"target": back_res.best_result.box}}
                            }
                        },
                    )
                    if result is None or not result.success:
                        return False
                    clicks += 1
                    probe_attempt = 0
                    loading_logged = False
                    blank_rechecked = False
                    # 点击返回后等待页面过渡，防止 0ms 连点打到刚切出的主页左上角公告横幅。
                    if real_img and not self._sleep_stoppable(context, self.POST_CLICK_SETTLE_SECONDS):
                        return False
                    continue

                if not real_img:
                    loading_res = self._recognize_loading(context, current_image)
                    if getattr(loading_res, "best_result", None):
                        # 加载是高频轮询状态，不输出 INFO；跨多次返回/加载也不能刷屏。
                        if not loading_logged:
                            logger.debug("页面加载中，等待完成...")
                            loading_logged = True
                        else:
                            logger.debug("仍在加载，继续等待")
                        if not ActionContext.sleep_probe(context, probe_attempt):
                            return False
                        probe_attempt += 1
                        # 下一轮重新截屏，同时检查返回和加载，不能复用加载前的返回结果。
                        continue

                # 点击后若落入短暂黑屏/淡出过渡帧，短等一次再复核，避免过早返回或漏点父页返回。
                if real_img and clicks > 0 and not blank_rechecked:
                    blank_rechecked = True
                    if not self._sleep_stoppable(context, self.BLANK_TRANSITION_RECHECK_SECONDS):
                        return False
                    continue

                logger.success("返回主页成功")
                return True

            logger.warning("尝试 15 次后仍未返回")
            return False
        finally:
            timeout_mgr.stop_monitoring(argv.node_name)

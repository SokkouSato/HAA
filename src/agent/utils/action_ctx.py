"""Stopping-aware MaaFW action/recognition primitives."""

from __future__ import annotations

import time
from typing import Any, Callable, Sequence, TypeVar

T = TypeVar("T")


class ActionContext:
    """Stateless wrapper enforcing stopping checks and v2 schemas for controller/recognition calls."""

    # 按 100ms×5、500ms×4、1s×3 阶梯递进探测，既能快速响应瞬时切屏，又能在长加载时降频节流
    DEFAULT_PROBE_SCHEDULE: tuple[float, ...] = (0.1,) * 5 + (0.5,) * 4 + (1.0,) * 3

    @classmethod
    def probe_delay(
        cls,
        attempt: int,
        schedule: Sequence[float] = DEFAULT_PROBE_SCHEDULE,
    ) -> float:
        if not schedule:
            return 0.0
        index = max(0, min(int(attempt), len(schedule) - 1))
        return float(schedule[index])

    @classmethod
    def sleep_probe(
        cls,
        context: Any,
        attempt: int,
        schedule: Sequence[float] = DEFAULT_PROBE_SCHEDULE,
    ) -> bool:
        """按阶梯间隔休眠一次，并在休眠前后检查 stopping 状态。"""
        if cls.stopping(context):
            return False
        delay = cls.probe_delay(attempt, schedule)
        if delay > 0:
            time.sleep(delay)
        return not cls.stopping(context)

    @classmethod
    def probe_until(
        cls,
        context: Any,
        probe: Callable[[Any], T | None],
        *,
        schedule: Sequence[float] = DEFAULT_PROBE_SCHEDULE,
        check_immediately: bool = False,
    ) -> T | None:
        """按阶梯探测间隔截屏并执行判定，命中首个非空结果立即返回。"""
        if check_immediately:
            image = cls.screencap(context)
            if image is None:
                return None
            result = probe(image)
            if result:
                return result

        for attempt in range(len(schedule)):
            if not cls.sleep_probe(context, attempt, schedule):
                return None
            image = cls.screencap(context)
            if image is None:
                return None
            result = probe(image)
            if result:
                return result
        return None

    @staticmethod
    def stopping(context: Any) -> bool:
        tasker = getattr(context, "tasker", None)
        return bool(getattr(tasker, "stopping", False))

    @classmethod
    def screencap(cls, context: Any):
        if cls.stopping(context):
            return None
        controller = context.tasker.controller
        job = controller.post_screencap().wait()
        if hasattr(job, "status") and not job.status.succeeded:
            return None
        return controller.cached_image

    @classmethod
    def ocr(cls, context: Any, image: Any, roi: list[int], expected: Any = None, **extra):
        if cls.stopping(context):
            return None
        param: dict[str, Any] = {"roi": list(roi)}
        if expected is not None:
            param["expected"] = expected
        param.update(extra)
        return context.run_recognition(
            "UtilsOCR",
            image,
            pipeline_override={"UtilsOCR": {"recognition": {"param": param}}},
        )

    @classmethod
    def template_match(
        cls,
        context: Any,
        image: Any,
        roi: list[int],
        template: Any,
        *,
        threshold: float = 0.8,
        order_by: str = "Score",
    ):
        if cls.stopping(context):
            return None
        return context.run_recognition(
            "UtilsTemplateMatch",
            image,
            pipeline_override={
                "UtilsTemplateMatch": {
                    "recognition": {
                        "param": {
                            "roi": list(roi),
                            "template": template,
                            "threshold": threshold,
                            "order_by": order_by,
                        }
                    }
                }
            },
        )

    @classmethod
    def click(cls, context: Any, box: Any) -> bool:
        if cls.stopping(context):
            return False
        target = [box[i] for i in range(4)] if not isinstance(box, list) else box
        res = context.run_action(
            "UtilsClick",
            box=target,
            pipeline_override={"UtilsClick": {"action": {"param": {"target": target}}}},
        )
        return res is not None and bool(getattr(res, "success", False))

    @classmethod
    def swipe(
        cls,
        context: Any,
        begin: list[int],
        end: list[int],
        *,
        duration: int = 500,
        end_hold: int = 500,
        box: list[int] | None = None,
    ) -> bool:
        if cls.stopping(context):
            return False
        res = context.run_action(
            "UtilsSwipe",
            box=box or list(begin),
            pipeline_override={
                "UtilsSwipe": {
                    "action": {
                        "param": {
                            "begin": list(begin),
                            "end": list(end),
                            "duration": int(duration),
                            "end_hold": int(end_hold),
                        }
                    }
                }
            },
        )
        return res is not None and bool(getattr(res, "success", False))

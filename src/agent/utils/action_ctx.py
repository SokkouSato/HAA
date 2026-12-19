"""Stopping-aware MaaFW action/recognition primitives."""

from __future__ import annotations

from collections import deque
import logging
import os
import threading
import time
from typing import Any, Callable, NamedTuple, Sequence, TypeVar

T = TypeVar("T")

MAX_STAGE_TIMINGS = 256
_ENV_RUN_ID = "HAA_RUN_ID"
_DEFAULT_RUN_ID = "standalone"


class StageTimingRecord(NamedTuple):
    """Lightweight immutable stage timing record for runtime telemetry."""

    run_id: str
    stage: str
    duration_ms: float
    ok: bool
    detail: str = ""

    def format_line(self) -> str:
        base = (
            f"[Telemetry] runId={self.run_id} stage={self.stage} "
            f"durationMs={self.duration_ms:.2f} ok={'true' if self.ok else 'false'}"
        )
        return f"{base} detail={self.detail}" if self.detail else base


_timing_lock = threading.Lock()
_stage_timings: deque[StageTimingRecord] = deque(maxlen=MAX_STAGE_TIMINGS)
_timing_callback: Callable[[StageTimingRecord], None] | None = None
_telemetry_logger: Any = None
_telemetry_logger_resolved = False


def resolve_run_id(run_id: str | None = None) -> str:
    """Resolve correlation runId from explicit argument, HAA_RUN_ID env, or standalone fallback."""
    if run_id is not None:
        candidate = str(run_id).strip()
        if candidate:
            return candidate
    env_val = os.environ.get(_ENV_RUN_ID, "").strip()
    return env_val or _DEFAULT_RUN_ID


def set_stage_timing_callback(
    callback: Callable[[StageTimingRecord], None] | None,
) -> None:
    """Register or clear an optional listener invoked for each recorded stage timing."""
    global _timing_callback
    with _timing_lock:
        _timing_callback = callback


def get_recent_stage_timings() -> list[StageTimingRecord]:
    """Return a snapshot list of recent stage timings (bounded by MAX_STAGE_TIMINGS)."""
    with _timing_lock:
        return list(_stage_timings)


def clear_stage_timings() -> None:
    """Clear the bounded in-memory stage timing ring buffer."""
    with _timing_lock:
        _stage_timings.clear()


def _get_telemetry_logger() -> Any:
    global _telemetry_logger, _telemetry_logger_resolved
    if _telemetry_logger_resolved:
        return _telemetry_logger
    _telemetry_logger_resolved = True
    try:
        from utils.logger import logger as agent_logger  # type: ignore[import-not-found]
        _telemetry_logger = agent_logger
    except Exception:
        _telemetry_logger = logging.getLogger("haa.agent.telemetry")
    return _telemetry_logger


def record_stage_timing(
    stage: str,
    start_perf: float,
    ok: bool,
    *,
    run_id: str | None = None,
    detail: str = "",
) -> StageTimingRecord:
    """Record a monotonic stage timing sample into the bounded ring, logger, and optional callback."""
    duration_ms = max(0.0, (time.perf_counter() - start_perf) * 1000.0)
    record = StageTimingRecord(
        run_id=resolve_run_id(run_id),
        stage=stage,
        duration_ms=duration_ms,
        ok=bool(ok),
        detail=detail,
    )
    with _timing_lock:
        _stage_timings.append(record)
        callback = _timing_callback
    try:
        _get_telemetry_logger().debug(record.format_line())
    except Exception:
        pass
    if callback is not None:
        try:
            callback(record)
        except Exception:
            pass
    return record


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
    def screencap(cls, context: Any, *, run_id: str | None = None):
        if cls.stopping(context):
            return None
        start_perf = time.perf_counter()
        ok = False
        detail = "post_screencap"
        try:
            controller = context.tasker.controller
            job = controller.post_screencap().wait()
            if hasattr(job, "status") and not job.status.succeeded:
                detail = "post_screencap_failed"
                return None
            image = controller.cached_image
            ok = image is not None
            return image
        except Exception:
            detail = "post_screencap_error"
            raise
        finally:
            record_stage_timing("screenshot", start_perf, ok, run_id=run_id, detail=detail)

    @classmethod
    def ocr(
        cls,
        context: Any,
        image: Any,
        roi: list[int],
        expected: Any = None,
        *,
        run_id: str | None = None,
        **extra,
    ):
        if cls.stopping(context):
            return None
        param: dict[str, Any] = {"roi": list(roi)}
        if expected is not None:
            param["expected"] = expected
        param.update(extra)
        start_perf = time.perf_counter()
        ok = False
        detail = "UtilsOCR"
        try:
            result = context.run_recognition(
                "UtilsOCR",
                image,
                pipeline_override={"UtilsOCR": {"recognition": {"param": param}}},
            )
            ok = result is not None
            return result
        except Exception:
            detail = "UtilsOCR_error"
            raise
        finally:
            record_stage_timing("ocr", start_perf, ok, run_id=run_id, detail=detail)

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

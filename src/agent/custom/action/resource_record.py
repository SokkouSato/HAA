from datetime import datetime
import json
import re
from maa.custom_recognition import CustomRecognition
from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.context import Context
from utils import logger, data_io, timeout_mgr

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


HOMEPAGE_TINY_ROIS = (
    ("Stone", (140, 592, 100, 28)),
    ("RF", (260, 594, 69, 24)),
    ("Coin", (355, 592, 110, 28)),
    ("AP", (320, 626, 76, 30)),
)
HOMEPAGE_TINY_BATCH_WIDTH = 160
HOMEPAGE_TINY_MIN_CONF = 0.70
_INT_RE = re.compile(r"^\d+$")
_AP_RE = re.compile(r"^(\d+)\s*/\s*(\d+)$")


def _is_valid_homepage_bgr(image) -> bool:
    return (
        np is not None
        and isinstance(image, np.ndarray)
        and image.ndim == 3
        and image.shape == (720, 1280, 3)
        and image.dtype == np.uint8
    )


def _parse_homepage_tiny_batch(
    batch_results,
    min_conf: float = HOMEPAGE_TINY_MIN_CONF,
) -> dict:
    parsed: dict = {}
    if not batch_results or len(batch_results) != len(HOMEPAGE_TINY_ROIS):
        return parsed
    for (field, _roi), item in zip(HOMEPAGE_TINY_ROIS, batch_results):
        try:
            raw_text, conf = item
        except (TypeError, ValueError):
            continue
        if conf is None or float(conf) < min_conf:
            continue
        cleaned = str(raw_text or "").replace(",", "").strip()
        if not cleaned:
            continue
        if field == "AP":
            m = _AP_RE.match(cleaned)
            if m:
                val, upper = int(m.group(1)), int(m.group(2))
                if upper > 0:
                    parsed["AP"] = (val, upper)
        else:
            if _INT_RE.match(cleaned):
                parsed[field] = int(cleaned)
    return parsed


def read_homepage_resources_tiny(
    image,
    engine=None,
    min_conf: float = HOMEPAGE_TINY_MIN_CONF,
) -> dict:
    """Single-batch Tiny DLL read for homepage Stone/RF/Coin/AP (<10 ms); returns {} on fallback."""
    if not _is_valid_homepage_bgr(image):
        return {}
    try:
        if engine is None:
            if tiny_ocr_ctypes is None:
                return {}
            engine = tiny_ocr_ctypes.try_get_engine(max_w=256)
            if engine is None:
                return {}
        crops = [
            image[y : y + h, x : x + w]
            for _field, (x, y, w, h) in HOMEPAGE_TINY_ROIS
        ]
        batch_results = engine.recognize_batch_bgr(
            crops,
            width=HOMEPAGE_TINY_BATCH_WIDTH,
            digit_only=False,
        )
        return _parse_homepage_tiny_batch(batch_results, min_conf=min_conf)
    except Exception as exc:
        logger.debug(f"ResourceRecord Tiny DLL 直读失败，回退 UtilsOCR: {exc}")
        return {}


@AgentServer.custom_action("ResourceRecord")
class ResourceRecord(CustomAction):
    def __init__(self):
        super().__init__()

    @staticmethod
    def _resolve_metric(argv: CustomAction.RunArg) -> str:
        raw = getattr(argv, "custom_action_param", "")
        if isinstance(raw, str) and raw.strip():
            try:
                parsed = json.loads(raw)
                if isinstance(parsed, dict) and parsed.get("metric"):
                    return str(parsed["metric"])
            except Exception:
                pass
        node_name = argv.node_name or ""
        if node_name.startswith("ResourceRecord."):
            return node_name.split(".", 1)[1]
        return ""

    @staticmethod
    def _load_resources():
        resources = data_io.read_app_state("resources", {})
        if not isinstance(resources, dict):
            resources = {}
        resources.setdefault("DP", {"value": 0, "last_updated": 0})
        resources.setdefault("AP", {"value": 0, "upper_limit": 0, "last_updated": 0})
        resources.setdefault("Stone", 0)
        resources.setdefault("RF", 0)
        return resources

    @staticmethod
    def _apply_tiny_homepage_results(resources: dict, parsed: dict, now: float) -> bool:
        updated = False
        if "Stone" in parsed:
            resources["Stone"] = parsed["Stone"]
            updated = True
        if "RF" in parsed:
            resources["RF"] = parsed["RF"]
            updated = True
        if "Coin" in parsed:
            resources["Coin"] = parsed["Coin"]
            updated = True
        if "AP" in parsed:
            val, upper = parsed["AP"]
            resources["AP"]["value"] = val
            resources["AP"]["upper_limit"] = upper
            resources["AP"]["last_updated"] = now
            updated = True
        if updated:
            ap_pair = parsed.get("AP")
            ap_str = f"{ap_pair[0]}/{ap_pair[1]}" if ap_pair else "-"
            logger.info(
                f"TinyOCR 首页资源直读: Stone={parsed.get('Stone', '-')}, "
                f"RF={parsed.get('RF', '-')}, Coin={parsed.get('Coin', '-')}, AP={ap_str}"
            )
        return updated

    def run(
        self,
        context: Context,
        argv: CustomAction.RunArg,
    ) -> bool:
        try:
            if timeout_mgr.check_timeout(argv.node_name):
                return False

            resources = self._load_resources()
            now = datetime.now().timestamp()
            updated = False
            metric = self._resolve_metric(argv)

            with _perf_span(
                "resource_record",
                backend="utils_ocr",
                metric=metric,
                fallback=False,
            ) as sp:
                tiny_parsed: dict = {}
                tiny_attempted = False
                if metric in ("Stone", "RF", "AP", "Coin", "Batch", "All"):
                    cached_image = getattr(
                        getattr(getattr(context, "tasker", None), "controller", None),
                        "cached_image",
                        None,
                    )
                    if cached_image is not None:
                        tiny_attempted = True
                        tiny_parsed = read_homepage_resources_tiny(cached_image)
                        if tiny_parsed:
                            updated = self._apply_tiny_homepage_results(resources, tiny_parsed, now)

                used_tiny = bool(tiny_parsed) and (metric in ("Batch", "All") or metric in tiny_parsed)
                if used_tiny:
                    sp.set(backend="tiny_dll", fallback=False)
                elif tiny_attempted:
                    sp.set(backend="utils_ocr", fallback=True)

                if metric not in ("Batch", "All") and metric not in tiny_parsed:
                    results = getattr(getattr(argv, "reco_detail", None), "filtered_results", None) or []

                    match metric:
                        case "DP":
                            if results:
                                num = len(results)
                                logger.info(f"当前 DP 数据: {num} / 3")
                                resources["DP"]["value"] = num
                                resources["DP"]["last_updated"] = now
                                updated = True
                        case "AP":
                            if results:
                                raw_text = results[0].text
                                nums = re.findall(r"(\d+)", raw_text)
                                if len(nums) >= 2:
                                    logger.info(f"当前 AP 数据: {nums[0]} / {nums[1]}")
                                    resources["AP"]["value"] = int(nums[0])
                                    resources["AP"]["upper_limit"] = int(nums[1])
                                    resources["AP"]["last_updated"] = now
                                    updated = True
                                else:
                                    logger.warning(f"AP OCR 文本格式不完整: {raw_text!r}")
                        case "Stone":
                            if results:
                                raw = results[0].text.replace(",", "").strip()
                                nums = re.findall(r"\d+", raw)
                                if nums:
                                    resources["Stone"] = int(nums[0])
                                    logger.info(f"当前石头: {nums[0]}")
                                    updated = True
                                else:
                                    logger.warning(f"石头 OCR 文本非数字: {raw!r}")
                        case "RF":
                            if results:
                                raw = results[0].text.replace(",", "").strip()
                                nums = re.findall(r"\d+", raw)
                                if nums:
                                    resources["RF"] = int(nums[0])
                                    logger.info(f"当前虹碎: {nums[0]}")
                                    updated = True
                                else:
                                    logger.warning(f"虹碎 OCR 文本非数字: {raw!r}")

                if updated:
                    data_io.write_app_state("resources", resources)
                sp.set(updated=updated)

            logger.info("资源记录流程执行完成")
            return True
        finally:
            timeout_mgr.stop_monitoring(argv.node_name)

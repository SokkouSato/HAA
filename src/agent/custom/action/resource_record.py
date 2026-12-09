from datetime import datetime
import json
import re
from maa.custom_recognition import CustomRecognition
from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.context import Context
from utils import logger, data_io, timeout_mgr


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
            results = getattr(getattr(argv, "reco_detail", None), "filtered_results", None) or []

            match self._resolve_metric(argv):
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

            logger.info("资源记录流程执行完成")
            return True
        finally:
            timeout_mgr.stop_monitoring(argv.node_name)

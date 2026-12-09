import json
from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.context import Context
from utils import timeout_mgr, info_share, logger


@AgentServer.custom_action("MissionLogic")
class MissionLogic(CustomAction):
    def __init__(self):
        super().__init__()

    @staticmethod
    def _session(context: Context):
        resolver = getattr(info_share, "session_for", None)
        return resolver(context) if callable(resolver) else info_share

    @staticmethod
    def _resolve_op(argv: CustomAction.RunArg) -> str:
        raw = getattr(argv, "custom_action_param", "")
        if isinstance(raw, str) and raw.strip():
            try:
                parsed = json.loads(raw)
                if isinstance(parsed, dict) and parsed.get("op"):
                    return str(parsed["op"])
            except Exception:
                pass
        match argv.node_name:
            case "Dungeon.Entry":
                return "reset_battle"
            case "CheckWeeklyMissions.Stop":
                return "check_weekly_stop"
            case "ShowSupporterScreen.SetRun":
                return "mark_run_complete"
        return ""

    def run(
        self,
        context: Context,
        argv: CustomAction.RunArg,
    ) -> bool:
        try:
            if timeout_mgr.check_timeout(argv.node_name):
                return False

            session = self._session(context)
            match self._resolve_op(argv):
                case "reset_battle":
                    if hasattr(session, "reset_battle_state"):
                        session.reset_battle_state()
                case "check_weekly_stop":
                    if session.is_first_run:
                        logger.info("[DEBUG]为本周第一次运行, 初始化每周任务状态")
                        session.show_support = False
                    if session.show_support:
                        logger.info("[DEBUG]每周任务已完成，跳过")
                        return True
                    logger.info("[DEBUG]每周任务未完成，继续监控")
                    return False
                case "mark_run_complete":
                    session.is_first_run = False

            return True
        finally:
            timeout_mgr.stop_monitoring(argv.node_name)
    

from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.context import Context
from utils import logger


@AgentServer.custom_action("DungeonFail")
class DungeonFail(CustomAction):
    """进入的并非目标地城时：报错、退回主页并向框架返回失败。"""

    def run(self, context: Context, argv: CustomAction.RunArg) -> bool:
        logger.error("进入的地城与所选不符（活动可能已结束或无入口），已中止并返回主页")
        try:
            tasker = getattr(context, "tasker", None)
            if not (tasker is not None and getattr(tasker, "stopping", False)):
                context.run_task("Global.GoBackToHomePage")
        except Exception:
            pass
        return False

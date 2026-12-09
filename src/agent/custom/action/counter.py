from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.context import Context
from utils import info_share
import json


@AgentServer.custom_action("Counter")
class Counter(CustomAction):
    def __init__(self):
        super().__init__()

    @staticmethod
    def _session(context: Context):
        resolver = getattr(info_share, "session_for", None)
        return resolver(context) if callable(resolver) else info_share

    @staticmethod
    def _parse_args(argv: CustomAction.RunArg) -> tuple[int, bool]:
        raw = json.loads(argv.custom_action_param)
        if isinstance(raw, dict):
            target = int(raw.get("target", 0) or 0)
            reset = bool(raw.get("reset", False)) or target == 0
            return target, reset
        target = int(raw)
        reset = argv.node_name == "Global.AutoCombat.CountClear" or target == 0
        return target, reset

    def run(
        self,
        context: Context,
        argv: CustomAction.RunArg,
    ) -> bool:
        target, should_reset = self._parse_args(argv)
        session = self._session(context)

        if should_reset:
            session.counter = 1
            return True

        current_count = session.counter
        print(f"[COUNTER] count={current_count} target={target}", flush=True)

        if current_count < target:
            session.counter = current_count + 1
            return True
        if hasattr(session, "reset_battle_state"):
            session.reset_battle_state()
        else:
            session.counter = 1
        return False

from dataclasses import dataclass, field
import json
import weakref
from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.context import Context
from utils import logger


DEFAULT_IGNORE_LIST = [
    "ATK", "DEF", "HP", "SP", "CD", "Energy", "Shield",
    "Damage", "Heal", "Buff", "Debuff", "进行度", "進行度",
    "COMPELETED", "x100",
]


def _default_drink_times() -> dict[str, int]:
    return {
        "All": 0,
        "Half": 0,
        "Mini": 0,
        "Ranpoil": 0,
    }


@dataclass
class SessionState:
    """单次 Tasker 会话的隔离状态，避免跨任务串味。"""

    is_first_run: bool = False
    combat_set: bool = False
    select_support_fast: bool = False
    auto_combat_mode: bool = False
    current_lang: str = ""
    current_quest_name: str = ""
    show_support: bool = False
    counter: int = 1
    leader_pos: list = field(default_factory=list)
    IGNORE_LIST: list[str] = field(default_factory=lambda: list(DEFAULT_IGNORE_LIST))
    drink_times: dict[str, int] = field(default_factory=_default_drink_times)

    def reset_battle_state(self) -> None:
        """重置单次作战会话状态，避免跨任务串联污染。"""
        self.combat_set = False
        self.auto_combat_mode = False
        self.leader_pos = []
        self.counter = 1
        self.drink_times = _default_drink_times()

    def reset_all(self) -> None:
        self.combat_set = False
        self.select_support_fast = False
        self.auto_combat_mode = False
        self.current_lang = ""
        self.current_quest_name = ""
        self.show_support = False
        self.counter = 1
        self.leader_pos = []
        self.drink_times = _default_drink_times()


class InfoShare(SessionState):
    IGNORE_LIST = list(DEFAULT_IGNORE_LIST)

    def __init__(self) -> None:
        super().__init__()
        self._sessions: dict[int, tuple[object, SessionState]] = {}

    def session_for(self, context=None) -> SessionState:
        """返回与当前 Tasker 绑定的独立 SessionState；无 Tasker 时退回默认状态。"""
        tasker = getattr(context, "tasker", None) if context is not None else None
        if tasker is None:
            return self
        key = id(tasker)
        cached = self._sessions.get(key)
        if cached is not None and cached[0] is tasker:
            return cached[1]
        session = SessionState(is_first_run=self.is_first_run)
        self._sessions[key] = (tasker, session)
        try:
            weakref.finalize(tasker, self._sessions.pop, key, None)
        except TypeError:
            if len(self._sessions) > 32:
                oldest_key = next(iter(self._sessions))
                self._sessions.pop(oldest_key, None)
        return session

    def reset_session(self, context=None) -> None:
        tasker = getattr(context, "tasker", None) if context is not None else None
        if tasker is None:
            self.reset_all()
            return
        self._sessions.pop(id(tasker), None)


info_share = InfoShare()


def get_session_state(context=None, shared=None) -> SessionState:
    """获取当前会话状态；测试注入非 InfoShare 替身时直接复用替身。"""
    target = shared if shared is not None else info_share
    resolver = getattr(target, "session_for", None)
    if callable(resolver):
        return resolver(context)
    return target


def reset_session_state(context=None, shared=None) -> None:
    target = shared if shared is not None else info_share
    reset_fn = getattr(target, "reset_session", None)
    if callable(reset_fn):
        reset_fn(context)
        return
    battle_reset = getattr(target, "reset_battle_state", None)
    if callable(battle_reset):
        battle_reset()


@AgentServer.custom_action("InfoShareAction")
class InfoShareAction(CustomAction):
    def __init__(self):
        super().__init__()

    def run(
        self,
        context: Context,
        argv: CustomAction.RunArg,
    ) -> bool:
        param = json.loads(argv.custom_action_param)
        session = get_session_state(context)

        if isinstance(param, dict):
            for key, value in param.items():
                if hasattr(session, key):
                    raw_value = getattr(session, key, None)
                    logger.info(f"存在键 {key}")

                    if isinstance(value, type(raw_value)):
                        logger.info(f"类型匹配, 更新 {key} 的值为 {value}")
                        setattr(session, key, value)
                    else:
                        logger.warning(f"类型不匹配, 无法更新 {key} 的值. 期望类型: {type(raw_value)}, 实际类型: {type(value)}")

                else:
                    logger.warning(f"SessionState 中不存在键 {key}, 无法更新")
        else:
            logger.warning(f"参数格式错误, 接收到 InfoShareAction 参数: {param}, 类型为: {type(param)}")
        return True

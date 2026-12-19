from collections import OrderedDict
from contextlib import contextmanager
import ctypes
from dataclasses import dataclass, field
import json
import threading
from typing import Iterator
import weakref
from maa.agent.agent_server import AgentServer
from maa.custom_action import CustomAction
from maa.context import Context
from utils import logger

try:
    from maa.event_sink import NotificationType
    from maa.tasker import TaskerEventSink
except Exception:  # pragma: no cover - fallback when maa event sink is stubbed
    from enum import IntEnum

    class NotificationType(IntEnum):  # type: ignore[no-redef]
        Unknown = 0
        Starting = 1
        Succeeded = 2
        Failed = 3
        Cancelled = 4

    class TaskerEventSink:  # type: ignore[no-redef]
        def on_tasker_task(self, tasker, noti_type, detail) -> None:
            pass


_MAX_HANDLE_SESSIONS = 64
_MAX_FALLBACK_SESSIONS = 32
_UNSET = object()


def _resolve_owner(context) -> object | None:
    """Resolve the session owner object from a Context or direct Tasker/stand-in."""
    if context is None:
        return None
    tasker = getattr(context, "tasker", _UNSET)
    if tasker is not _UNSET:
        return tasker
    return context


def _native_handle_key(owner: object) -> int | None:
    """Return non-zero native pointer value for MaaFramework ctypes handles."""
    handle = getattr(owner, "_handle", None)
    if isinstance(handle, ctypes.c_void_p) and handle.value:
        return int(handle.value)
    return None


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

    def __init__(
        self,
        *,
        max_handle_sessions: int = _MAX_HANDLE_SESSIONS,
        max_fallback_sessions: int = _MAX_FALLBACK_SESSIONS,
    ) -> None:
        super().__init__()
        self._lock = threading.RLock()
        self._sessions: weakref.WeakKeyDictionary[object, SessionState] = weakref.WeakKeyDictionary()
        self._unhashable_weak_sessions: dict[int, tuple[weakref.ref, SessionState]] = {}
        self._handle_sessions: OrderedDict[int, SessionState] = OrderedDict()
        self._owned_handle_refs: dict[int, weakref.ref] = {}
        self._fallback_sessions: OrderedDict[int, tuple[object, SessionState]] = OrderedDict()
        self._max_handle_sessions = max(1, int(max_handle_sessions))
        self._max_fallback_sessions = max(1, int(max_fallback_sessions))

    def _prune_dead_unhashable_locked(self) -> None:
        dead_keys = [
            key
            for key, (ref, _) in self._unhashable_weak_sessions.items()
            if ref() is None
        ]
        for key in dead_keys:
            self._unhashable_weak_sessions.pop(key, None)

    def _get_or_create_handle_session_locked(
        self,
        owner: object,
        handle_key: int,
    ) -> SessionState:
        session = self._handle_sessions.get(handle_key)
        if session is not None:
            self._handle_sessions.move_to_end(handle_key)
            return session

        session = SessionState(is_first_run=self.is_first_run)
        self._handle_sessions[handle_key] = session
        if getattr(owner, "_own", False):
            self_ref = weakref.ref(self)

            def _evict_owned_handle(dead_ref, _key=handle_key, _self_ref=self_ref) -> None:
                inst = _self_ref()
                if inst is None:
                    return
                with inst._lock:
                    if inst._owned_handle_refs.get(_key) is dead_ref:
                        inst._owned_handle_refs.pop(_key, None)
                        inst._handle_sessions.pop(_key, None)

            try:
                self._owned_handle_refs[handle_key] = weakref.ref(owner, _evict_owned_handle)
            except TypeError:
                pass

        while len(self._handle_sessions) > self._max_handle_sessions:
            evicted_key, _ = self._handle_sessions.popitem(last=False)
            self._owned_handle_refs.pop(evicted_key, None)
        return session

    def session_for(self, context=None) -> SessionState:
        """返回与当前 Tasker/上下文绑定的独立 SessionState；无归属对象时退回默认状态。"""
        owner = _resolve_owner(context)
        if owner is None:
            return self

        with self._lock:
            handle_key = _native_handle_key(owner)
            if handle_key is not None:
                return self._get_or_create_handle_session_locked(owner, handle_key)

            # 1) 首选 WeakKeyDictionary：对弱引用且可哈希对象零强引用，GC 自动清理
            try:
                return self._sessions[owner]
            except KeyError:
                session = SessionState(is_first_run=self.is_first_run)
                self._sessions[owner] = session
                return session
            except TypeError:
                pass

            # 2) 对弱引用但不可哈希对象（如未设置 unsafe_hash 的 dataclass）使用 weakref.ref 回调清理
            obj_id = id(owner)
            cached_weak = self._unhashable_weak_sessions.get(obj_id)
            if cached_weak is not None and cached_weak[0]() is owner:
                return cached_weak[1]

            self_ref = weakref.ref(self)

            def _evict_unhashable(dead_ref, _key=obj_id, _self_ref=self_ref) -> None:
                inst = _self_ref()
                if inst is None:
                    return
                with inst._lock:
                    entry = inst._unhashable_weak_sessions.get(_key)
                    if entry is not None and entry[0] is dead_ref:
                        inst._unhashable_weak_sessions.pop(_key, None)

            try:
                owner_ref = weakref.ref(owner, _evict_unhashable)
            except TypeError:
                owner_ref = None

            if owner_ref is not None:
                session = SessionState(is_first_run=self.is_first_run)
                self._unhashable_weak_sessions[obj_id] = (owner_ref, session)
                return session

            # 3) 对不可弱引用对象（如测试替身 SimpleNamespace）使用有界 LRU 兜底，并支持显式清理
            cached_fallback = self._fallback_sessions.get(obj_id)
            if cached_fallback is not None and cached_fallback[0] is owner:
                self._fallback_sessions.move_to_end(obj_id)
                return cached_fallback[1]

            session = SessionState(is_first_run=self.is_first_run)
            self._fallback_sessions[obj_id] = (owner, session)
            while len(self._fallback_sessions) > self._max_fallback_sessions:
                self._fallback_sessions.popitem(last=False)
            return session

    def has_session(self, context) -> bool:
        """检查指定上下文/Tasker 当前是否持有独立会话（不触发创建）。"""
        owner = _resolve_owner(context)
        if owner is None:
            return False

        with self._lock:
            handle_key = _native_handle_key(owner)
            if handle_key is not None:
                return handle_key in self._handle_sessions

            try:
                _ = self._sessions[owner]
                return True
            except KeyError:
                return False
            except TypeError:
                pass

            obj_id = id(owner)
            cached_weak = self._unhashable_weak_sessions.get(obj_id)
            if cached_weak is not None and cached_weak[0]() is owner:
                return True

            cached_fallback = self._fallback_sessions.get(obj_id)
            return cached_fallback is not None and cached_fallback[0] is owner

    def clear_session(self, context=None) -> bool:
        """显式立即清理指定上下文/Tasker 对应的会话（不依赖 GC）。"""
        owner = _resolve_owner(context)
        if owner is None:
            with self._lock:
                self.reset_all()
            return False

        with self._lock:
            handle_key = _native_handle_key(owner)
            if handle_key is not None:
                self._owned_handle_refs.pop(handle_key, None)
                removed = self._handle_sessions.pop(handle_key, None)
                if removed is not None:
                    removed.reset_all()
                    return True
                return False

            try:
                removed = self._sessions.pop(owner)
                removed.reset_all()
                return True
            except KeyError:
                return False
            except TypeError:
                pass

            obj_id = id(owner)
            cached_weak = self._unhashable_weak_sessions.get(obj_id)
            if cached_weak is not None and cached_weak[0]() is owner:
                self._unhashable_weak_sessions.pop(obj_id, None)
                cached_weak[1].reset_all()
                return True

            cached_fallback = self._fallback_sessions.get(obj_id)
            if cached_fallback is not None and cached_fallback[0] is owner:
                self._fallback_sessions.pop(obj_id, None)
                cached_fallback[1].reset_all()
                return True
            return False

    def cleanup(self, context=None) -> bool:
        """clear_session 的语义别名，用于任务结束/取消/异常退出的显式回收。"""
        return self.clear_session(context)

    def reset_session(self, context=None) -> None:
        self.clear_session(context)

    def clear_all_sessions(self) -> int:
        """清空所有隔离会话并重置默认状态，返回清理的隔离会话总数。"""
        with self._lock:
            self._prune_dead_unhashable_locked()
            removed_sessions: list[SessionState] = list(self._sessions.values())
            removed_sessions.extend(session for _, session in self._unhashable_weak_sessions.values())
            removed_sessions.extend(self._handle_sessions.values())
            removed_sessions.extend(session for _, session in self._fallback_sessions.values())

            self._sessions.clear()
            self._unhashable_weak_sessions.clear()
            self._handle_sessions.clear()
            self._owned_handle_refs.clear()
            self._fallback_sessions.clear()

            for session in removed_sessions:
                session.reset_all()
            self.reset_all()
            return len(removed_sessions)

    def active_session_count(self) -> int:
        """返回当前仍驻留的隔离会话数量。"""
        with self._lock:
            self._prune_dead_unhashable_locked()
            return (
                len(self._sessions)
                + len(self._unhashable_weak_sessions)
                + len(self._handle_sessions)
                + len(self._fallback_sessions)
            )

    @contextmanager
    def session_scope(self, context=None) -> Iterator[SessionState]:
        """任务级会话上下文管理器：正常完成、取消或异常退出均立即显式清理。"""
        session = self.session_for(context)
        try:
            yield session
        finally:
            self.clear_session(context)


info_share = InfoShare()


def get_session_state(context=None, shared=None) -> SessionState:
    """获取当前会话状态；测试注入非 InfoShare 替身时直接复用替身。"""
    target = shared if shared is not None else info_share
    resolver = getattr(target, "session_for", None)
    if callable(resolver):
        return resolver(context)
    return target


def clear_session_state(context=None, shared=None) -> bool:
    """显式清理当前会话状态；返回是否移除了独立会话。"""
    target = shared if shared is not None else info_share
    clear_fn = getattr(target, "clear_session", None)
    if callable(clear_fn):
        return bool(clear_fn(context))
    reset_fn = getattr(target, "reset_session", None)
    if callable(reset_fn):
        reset_fn(context)
        return False
    battle_reset = getattr(target, "reset_battle_state", None)
    if callable(battle_reset):
        battle_reset()
    return False


def cleanup_session_state(context=None, shared=None) -> bool:
    """clear_session_state 的语义别名。"""
    return clear_session_state(context, shared=shared)


def reset_session_state(context=None, shared=None) -> None:
    clear_session_state(context, shared=shared)


@contextmanager
def session_scope(context=None, shared=None) -> Iterator[SessionState]:
    """模块级会话作用域，兼容 InfoShare 及测试注入替身。"""
    target = shared if shared is not None else info_share
    scope_fn = getattr(target, "session_scope", None)
    if callable(scope_fn):
        with scope_fn(context) as session:
            yield session
        return
    session = get_session_state(context, shared=target)
    try:
        yield session
    finally:
        clear_session_state(context, shared=target)


class InfoShareTaskerSink(TaskerEventSink):
    """在 MaaFramework 任务结束、失败或取消时立即显式清理对应 Tasker 会话。"""

    _TERMINAL_TYPES = (
        NotificationType.Succeeded,
        NotificationType.Failed,
        NotificationType.Cancelled,
    )

    def __init__(self, shared: InfoShare | None = None) -> None:
        super().__init__()
        self._shared = shared

    def on_tasker_task(self, tasker, noti_type: NotificationType, detail) -> None:
        if noti_type in self._TERMINAL_TYPES:
            target = self._shared if self._shared is not None else info_share
            target.clear_session(tasker)


def register_tasker_lifecycle_sink(
    agent_server=AgentServer,
    shared: InfoShare | None = None,
) -> InfoShareTaskerSink | None:
    """在 AgentServer 上注册任务生命周期监听器，任务完成/失败/取消时立即清理会话。"""
    add_sink = getattr(agent_server, "add_tasker_sink", None)
    if not callable(add_sink):
        return None
    set_props = getattr(agent_server, "_set_api_properties", None)
    if callable(set_props):
        set_props()
    sink = InfoShareTaskerSink(shared=shared)
    add_sink(sink)
    return sink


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

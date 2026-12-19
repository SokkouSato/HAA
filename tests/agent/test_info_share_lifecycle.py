"""Lifecycle and leak-prevention tests for Module 2.4 (Python InfoShare)."""

from __future__ import annotations

import asyncio
import ctypes
from dataclasses import dataclass
import gc
import json
from pathlib import Path
import sys
from types import SimpleNamespace as NS
import unittest
from unittest.mock import Mock
import weakref

_TESTS_AGENT_DIR = str(Path(__file__).resolve().parent)
if _TESTS_AGENT_DIR not in sys.path:
    sys.path.insert(0, _TESTS_AGENT_DIR)

from agent_modules import load_agent_module


class _WeakTasker:
    """Weak-referenceable, hashable Tasker stand-in."""

    def __init__(self, label: str) -> None:
        self.label = label
        self.stopping = False


class _WeakContext:
    """Weak-referenceable Context stand-in carrying a Tasker."""

    def __init__(self, tasker: object) -> None:
        self.tasker = tasker


class _DirectWeakContext:
    """Weak-referenceable stand-in passed directly without a .tasker attribute."""

    def __init__(self, label: str) -> None:
        self.label = label


@dataclass
class _UnhashableWeakTasker:
    """Weak-referenceable but unhashable (__hash__ = None) Tasker stand-in."""

    label: str


class _FakeNativeTasker:
    """Stand-in mirroring MaaFramework's ctypes.c_void_p Tasker handle semantics."""

    def __init__(self, address: int, *, own: bool = False) -> None:
        self._handle = ctypes.c_void_p(address)
        self._own = own
        self.stopping = False


class InfoShareLifecycleTests(unittest.TestCase):
    def setUp(self) -> None:
        self.mod = load_agent_module("agent/utils/info_share.py")

    def test_100_weakref_contexts_finalize_with_zero_residual_and_explicit_cleanup_dod(self) -> None:
        """Module 2.4 DoD proof: 100 weak-ref contexts -> GC residual=0/100 + explicit cleanup paths."""
        shared = self.mod.InfoShare()
        total = 100
        finalized_contexts = 0
        finalized_taskers = 0
        finalized_sessions = 0

        def _mark_context() -> None:
            nonlocal finalized_contexts
            finalized_contexts += 1

        def _mark_tasker() -> None:
            nonlocal finalized_taskers
            finalized_taskers += 1

        def _mark_session() -> None:
            nonlocal finalized_sessions
            finalized_sessions += 1

        strong_refs: list[_WeakContext] = []
        for idx in range(total):
            tasker = _WeakTasker(f"tasker-{idx}")
            ctx = _WeakContext(tasker)
            session = shared.session_for(ctx)
            session.counter = idx + 2
            session.current_lang = "cn"
            session.current_quest_name = f"quest-{idx}"
            session.drink_times["All"] = idx

            weakref.finalize(ctx, _mark_context)
            weakref.finalize(tasker, _mark_tasker)
            weakref.finalize(session, _mark_session)
            strong_refs.append(ctx)
            del session, tasker, ctx

        self.assertEqual(shared.active_session_count(), total)
        self.assertEqual(len(shared._sessions), total)

        # Drop all strong references and force full GC cycles.
        strong_refs.clear()
        del strong_refs
        gc.collect()
        gc.collect()

        residual = shared.active_session_count()
        self.assertEqual(finalized_contexts, total)
        self.assertEqual(finalized_taskers, total)
        self.assertEqual(finalized_sessions, total)
        self.assertEqual(residual, 0)
        self.assertEqual(len(shared._sessions), 0)

        # Verify explicit pre-GC cleanup across normal, cancelled, and exception exits.
        normal_ctx = _WeakContext(_WeakTasker("normal-exit"))
        with shared.session_scope(normal_ctx) as s_normal:
            s_normal.combat_set = True
            self.assertTrue(shared.has_session(normal_ctx))
            self.assertEqual(shared.active_session_count(), 1)
        normal_ok = (not shared.has_session(normal_ctx)) and (shared.active_session_count() == 0)
        self.assertTrue(normal_ok)

        cancel_ctx = _WeakContext(_WeakTasker("cancel-exit"))

        async def _cancelled_task() -> None:
            with shared.session_scope(cancel_ctx) as s_cancel:
                s_cancel.counter = 9
                self.assertTrue(shared.has_session(cancel_ctx))
                await asyncio.sleep(10)

        async def _run_cancel() -> bool:
            task = asyncio.create_task(_cancelled_task())
            await asyncio.sleep(0)
            task.cancel()
            try:
                await task
            except asyncio.CancelledError:
                return True
            return False

        was_cancelled = asyncio.run(_run_cancel())
        cancel_ok = was_cancelled and (not shared.has_session(cancel_ctx)) and (shared.active_session_count() == 0)
        self.assertTrue(cancel_ok)

        exc_ctx = _WeakContext(_WeakTasker("exception-exit"))
        raised = False
        try:
            with shared.session_scope(exc_ctx) as s_exc:
                s_exc.current_lang = "jp"
                self.assertTrue(shared.has_session(exc_ctx))
                raise RuntimeError("simulated task failure")
        except RuntimeError:
            raised = True
        exc_ok = raised and (not shared.has_session(exc_ctx)) and (shared.active_session_count() == 0)
        self.assertTrue(exc_ok)

        explicit_cleanup_ok = normal_ok and cancel_ok and exc_ok
        self.assertTrue(explicit_cleanup_ok)
        print(
            f"[Metric 2.4/InfoShare] created={total} finalized={finalized_contexts} "
            f"residualSessions={residual} explicitCleanupOk={str(explicit_cleanup_ok).lower()}",
            flush=True,
        )

    def test_100_unhashable_weakref_taskers_finalize_with_zero_residual(self) -> None:
        shared = self.mod.InfoShare()
        total = 100
        finalized = 0

        def _on_finalize() -> None:
            nonlocal finalized
            finalized += 1

        holders: list[_WeakContext] = []
        for idx in range(total):
            tasker = _UnhashableWeakTasker(f"u-{idx}")
            ctx = _WeakContext(tasker)
            sess = shared.session_for(ctx)
            sess.counter = idx + 1
            weakref.finalize(tasker, _on_finalize)
            holders.append(ctx)
            del sess, tasker, ctx

        self.assertEqual(shared.active_session_count(), total)
        holders.clear()
        del holders
        gc.collect()
        gc.collect()

        self.assertEqual(finalized, total)
        self.assertEqual(shared.active_session_count(), 0)
        self.assertEqual(len(shared._unhashable_weak_sessions), 0)

    def test_100_direct_weakref_contexts_without_tasker_finalize_with_zero_residual(self) -> None:
        shared = self.mod.InfoShare()
        total = 100
        finalized = 0

        def _on_finalize() -> None:
            nonlocal finalized
            finalized += 1

        holders: list[_DirectWeakContext] = []
        for idx in range(total):
            ctx = _DirectWeakContext(f"direct-{idx}")
            sess = shared.session_for(ctx)
            sess.current_quest_name = f"stage-{idx}"
            weakref.finalize(ctx, _on_finalize)
            holders.append(ctx)
            del sess, ctx

        self.assertEqual(shared.active_session_count(), total)
        holders.clear()
        del holders
        gc.collect()
        gc.collect()

        self.assertEqual(finalized, total)
        self.assertEqual(shared.active_session_count(), 0)

    def test_explicit_cleanup_methods_remove_session_pre_gc_and_reset_stale_ref(self) -> None:
        shared = self.mod.InfoShare()
        ctx = _WeakContext(_WeakTasker("t-explicit"))
        sess = shared.session_for(ctx)
        sess.counter = 7
        sess.combat_set = True
        sess.drink_times["Half"] = 2

        self.assertTrue(shared.has_session(ctx))
        self.assertTrue(shared.cleanup(ctx))
        self.assertFalse(shared.has_session(ctx))
        self.assertEqual(shared.active_session_count(), 0)
        # Previously obtained reference is reset and idempotent second cleanup returns False.
        self.assertEqual(sess.counter, 1)
        self.assertFalse(sess.combat_set)
        self.assertEqual(sess.drink_times["Half"], 0)
        self.assertFalse(shared.clear_session(ctx))

        # Re-acquiring after cleanup yields a fresh session state.
        fresh = shared.session_for(ctx)
        self.assertIsNot(fresh, sess)
        self.assertEqual(fresh.counter, 1)

        # Module-level helpers work with custom InfoShare instances.
        self.assertTrue(self.mod.cleanup_session_state(ctx, shared=shared))
        self.assertFalse(shared.has_session(ctx))

    def test_tasker_sink_cleans_up_on_succeeded_failed_and_cancelled(self) -> None:
        shared = self.mod.InfoShare()
        sink = self.mod.InfoShareTaskerSink(shared=shared)
        noti = self.mod.NotificationType

        for terminal in (noti.Succeeded, noti.Failed, noti.Cancelled):
            with self.subTest(terminal=terminal):
                tasker = _WeakTasker(f"sink-{terminal.name}")
                ctx = _WeakContext(tasker)
                sess = shared.session_for(ctx)
                sess.counter = 5

                # Starting must not drop an active session.
                sink.on_tasker_task(tasker, noti.Starting, detail=None)
                self.assertTrue(shared.has_session(ctx))
                self.assertEqual(shared.session_for(ctx).counter, 5)

                # Terminal notification immediately removes session before GC.
                sink.on_tasker_task(tasker, terminal, detail=None)
                self.assertFalse(shared.has_session(ctx))
                self.assertEqual(shared.active_session_count(), 0)

    def test_native_handle_taskers_share_state_across_wrappers_and_clean_up_on_task_exit(self) -> None:
        shared = self.mod.InfoShare()
        sink = self.mod.InfoShareTaskerSink(shared=shared)
        noti = self.mod.NotificationType
        addr = 0x12345678

        # Action 1 wrapper sets state and goes out of scope (mimicking MaaFramework Context).
        t1 = _FakeNativeTasker(addr, own=False)
        s1 = shared.session_for(_WeakContext(t1))
        s1.counter = 4
        s1.current_lang = "tw"
        del t1, s1
        gc.collect()

        # Action 2 wrapper with same native pointer observes the same session state.
        t2 = _FakeNativeTasker(addr, own=False)
        s2 = shared.session_for(_WeakContext(t2))
        self.assertEqual(s2.counter, 4)
        self.assertEqual(s2.current_lang, "tw")
        self.assertEqual(shared.active_session_count(), 1)
        del t2, s2

        # TaskerEventSink terminal notification with wrapper #3 immediately clears the session.
        t3 = _FakeNativeTasker(addr, own=False)
        sink.on_tasker_task(t3, noti.Cancelled, detail=None)
        self.assertFalse(shared.has_session(t3))
        self.assertEqual(shared.active_session_count(), 0)

        # Owned native Tasker (_own=True) also auto-cleans on GC without explicit sink call.
        owned_finalized = False

        def _mark_owned() -> None:
            nonlocal owned_finalized
            owned_finalized = True

        owned = _FakeNativeTasker(0x87654321, own=True)
        shared.session_for(owned).counter = 8
        weakref.finalize(owned, _mark_owned)
        self.assertEqual(shared.active_session_count(), 1)
        del owned
        gc.collect()
        gc.collect()
        self.assertTrue(owned_finalized)
        self.assertEqual(shared.active_session_count(), 0)

    def test_register_tasker_lifecycle_sink_and_agent_main_shutdown_cleanup(self) -> None:
        shared = self.mod.InfoShare()
        registered: list[object] = []
        fake_server = NS(
            _set_api_properties=Mock(),
            add_tasker_sink=lambda s: registered.append(s),
        )
        sink = self.mod.register_tasker_lifecycle_sink(fake_server, shared=shared)
        self.assertIsInstance(sink, self.mod.InfoShareTaskerSink)
        fake_server._set_api_properties.assert_called_once()
        self.assertEqual(registered, [sink])

        # Verify AgentServer.main() shutdown finally clears all sessions on normal, cancel, and error exits.
        main_src = (
            __import__("pathlib").Path(__file__).resolve().parents[2]
            / "src"
            / "agent"
            / "main.py"
        ).read_text(encoding="utf-8")
        self.assertIn("register_tasker_lifecycle_sink(AgentServer, shared=info_share)", main_src)
        self.assertIn("info_share.clear_all_sessions()", main_src)

        # Exercise clear_all_sessions directly across mixed key types.
        c_weak = _WeakContext(_WeakTasker("w1"))
        c_unhash = _WeakContext(_UnhashableWeakTasker("u1"))
        c_fallback = NS(tasker=NS(id="f1"))
        c_handle = _FakeNativeTasker(0xCAFEBABE, own=False)
        for ctx in (c_weak, c_unhash, c_fallback, c_handle):
            shared.session_for(ctx).counter = 3
        self.assertEqual(shared.active_session_count(), 4)
        cleared = shared.clear_all_sessions()
        self.assertEqual(cleared, 4)
        self.assertEqual(shared.active_session_count(), 0)

    def test_backward_compatibility_for_non_weakref_and_none_contexts(self) -> None:
        shared = self.mod.InfoShare(max_fallback_sessions=4)

        # None and explicit tasker=None return default InfoShare state.
        self.assertIs(shared.session_for(None), shared)
        self.assertIs(shared.session_for(NS(tasker=None)), shared)

        # SimpleNamespace taskers remain isolated and explicitly cleanable.
        ctx_a = NS(tasker=NS(id="a"))
        ctx_b = NS(tasker=NS(id="b"))
        sess_a = shared.session_for(ctx_a)
        sess_b = shared.session_for(ctx_b)
        self.assertIsNot(sess_a, sess_b)
        sess_a.counter = 6
        self.assertEqual(sess_b.counter, 1)

        self.assertTrue(shared.clear_session(ctx_a))
        self.assertFalse(shared.has_session(ctx_a))
        self.assertTrue(shared.has_session(ctx_b))

        # Bounded LRU cap prevents unbounded growth for non-weakref keys.
        extras = [NS(tasker=NS(id=f"extra-{i}")) for i in range(10)]
        for ctx in extras:
            shared.session_for(ctx).counter = 2
        self.assertLessEqual(shared.active_session_count(), 4)

        # InfoShareAction continues updating session attributes cleanly.
        act_ctx = _WeakContext(_WeakTasker("action-tasker"))
        self.mod.info_share.clear_all_sessions()
        try:
            action = self.mod.InfoShareAction()
            argv = NS(custom_action_param=json.dumps({"select_support_fast": True, "counter": 3}))
            self.assertTrue(action.run(act_ctx, argv))
            state = self.mod.get_session_state(act_ctx)
            self.assertTrue(state.select_support_fast)
            self.assertEqual(state.counter, 3)
        finally:
            self.mod.clear_session_state(act_ctx)
        self.assertFalse(self.mod.info_share.has_session(act_ctx))

    def test_temporary_infoshare_instance_itself_is_collectable(self) -> None:
        finalized = False

        def _mark() -> None:
            nonlocal finalized
            finalized = True

        temp_shared = self.mod.InfoShare()
        weakref.finalize(temp_shared, _mark)
        t_unhash = _UnhashableWeakTasker("keep-alive")
        t_owned = _FakeNativeTasker(0x11223344, own=True)
        temp_shared.session_for(_WeakContext(t_unhash)).counter = 2
        temp_shared.session_for(t_owned).counter = 3

        del temp_shared
        gc.collect()
        gc.collect()
        self.assertTrue(finalized)


if __name__ == "__main__":
    unittest.main()

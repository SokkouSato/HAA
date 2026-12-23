"""Lightweight, zero-dependency structured runtime telemetry for HAA Agent.

Features:
- Bounded in-memory ring buffer (default MAX_EVENTS = 512) to prevent unbounded
  memory growth during long-running sessions.
- Microsecond-scale `span()` context manager and `record()` helper with zero
  disk I/O unless `HAA_PERF_TRACE` is set to a JSONL file path.
- Windows private memory (`PrivateUsage` / `WorkingSetSize`) readout via stdlib
  `ctypes` (`GetProcessMemoryInfo`), with safe fallback on non-Windows hosts.
- All internal telemetry failures are silently swallowed so automation control
  flow is never interrupted.
"""

from __future__ import annotations

from collections import deque
import json
import os
import sys
import tempfile
import threading
import time
from typing import Any

MAX_EVENTS = 512
TRACE_ENV_VAR = "HAA_PERF_TRACE"

_LOCK = threading.Lock()
_EVENTS: deque[dict[str, Any]] = deque(maxlen=MAX_EVENTS)


def _build_win32_memory_reader():
    if os.name != "nt":
        return None
    try:
        import ctypes
        from ctypes import wintypes

        class _ProcessMemoryCountersEx(ctypes.Structure):
            _fields_ = [
                ("cb", wintypes.DWORD),
                ("PageFaultCount", wintypes.DWORD),
                ("PeakWorkingSetSize", ctypes.c_size_t),
                ("WorkingSetSize", ctypes.c_size_t),
                ("QuotaPeakPagedPoolUsage", ctypes.c_size_t),
                ("QuotaPagedPoolUsage", ctypes.c_size_t),
                ("QuotaPeakNonPagedPoolUsage", ctypes.c_size_t),
                ("QuotaNonPagedPoolUsage", ctypes.c_size_t),
                ("PagefileUsage", ctypes.c_size_t),
                ("PeakPagefileUsage", ctypes.c_size_t),
                ("PrivateUsage", ctypes.c_size_t),
            ]

        kernel32 = ctypes.windll.kernel32
        kernel32.GetCurrentProcess.restype = wintypes.HANDLE
        proc_handle = kernel32.GetCurrentProcess()

        get_mem_info = getattr(kernel32, "K32GetProcessMemoryInfo", None)
        if get_mem_info is None:
            psapi = ctypes.windll.psapi
            get_mem_info = psapi.GetProcessMemoryInfo

        get_mem_info.argtypes = [
            wintypes.HANDLE,
            ctypes.POINTER(_ProcessMemoryCountersEx),
            wintypes.DWORD,
        ]
        get_mem_info.restype = wintypes.BOOL

        cb_size = ctypes.sizeof(_ProcessMemoryCountersEx)
        byref = ctypes.byref
        inv_mb = 1.0 / (1024.0 * 1024.0)

        def _read() -> tuple[float, float]:
            counters = _ProcessMemoryCountersEx()
            counters.cb = cb_size
            if get_mem_info(proc_handle, byref(counters), cb_size):
                private_bytes = counters.PrivateUsage or counters.WorkingSetSize
                return (private_bytes * inv_mb, counters.WorkingSetSize * inv_mb)
            return (0.0, 0.0)

        return _read
    except Exception:
        return None


_WIN32_MEM_READER = _build_win32_memory_reader()


def _read_process_memory_pair_mb() -> tuple[float, float]:
    """Return (private_mb, working_set_mb); safely degrades to (0.0, 0.0)."""
    try:
        if _WIN32_MEM_READER is not None:
            return _WIN32_MEM_READER()
        import resource

        usage = resource.getrusage(resource.RUSAGE_SELF)
        rss = float(getattr(usage, "ru_maxrss", 0.0) or 0.0)
        if rss <= 0.0:
            return (0.0, 0.0)
        mb = rss / (1024.0 * 1024.0) if sys.platform == "darwin" else rss / 1024.0
        return (mb, mb)
    except Exception:
        return (0.0, 0.0)


def get_process_memory_mb() -> float:
    """Return current process private memory usage in MiB (or WorkingSet fallback)."""
    private_mb, _ = _read_process_memory_pair_mb()
    return round(private_mb, 3)


def get_process_memory_info() -> dict[str, float]:
    """Return dict with `private_mb` and `working_set_mb` in MiB."""
    private_mb, ws_mb = _read_process_memory_pair_mb()
    return {
        "private_mb": round(private_mb, 3),
        "working_set_mb": round(ws_mb, 3),
    }


def _append_trace_line(trace_path: str, event: dict[str, Any]) -> None:
    try:
        parent = os.path.dirname(trace_path)
        if parent and not os.path.exists(parent):
            os.makedirs(parent, exist_ok=True)
        line = json.dumps(event, ensure_ascii=False, separators=(",", ":"), default=str)
        with open(trace_path, "a", encoding="utf-8") as fh:
            fh.write(line + "\n")
    except Exception:
        pass


def record(
    stage: str,
    elapsed_ms: float,
    *,
    backend: str = "",
    ok: bool = True,
    private_mb: float | None = None,
    meta: dict[str, Any] | None = None,
    **extra_meta: Any,
) -> dict[str, Any] | None:
    """Record a single telemetry event into the ring buffer and optional JSONL trace."""
    try:
        merged_meta: dict[str, Any] = dict(meta) if isinstance(meta, dict) else {}
        if extra_meta:
            merged_meta.update(extra_meta)

        if private_mb is None:
            priv_val = round(_read_process_memory_pair_mb()[0], 3)
        else:
            priv_val = round(max(0.0, float(private_mb)), 3)

        event: dict[str, Any] = {
            "ts": round(time.time(), 6),
            "stage": str(stage or ""),
            "backend": str(backend or ""),
            "elapsed_ms": round(max(0.0, float(elapsed_ms)), 4),
            "private_mb": priv_val,
            "ok": bool(ok),
            "meta": merged_meta,
        }

        trace_path = (os.environ.get(TRACE_ENV_VAR) or "").strip()
        with _LOCK:
            _EVENTS.append(event)
            if trace_path:
                _append_trace_line(trace_path, event)
        return event
    except Exception:
        return None


class _SpanHandle:
    """Mutable handle yielded by `span()` for updating backend/ok/meta in-flight."""

    __slots__ = ("stage", "backend", "ok", "meta")

    def __init__(self, stage: str, backend: str, meta: dict[str, Any]):
        self.stage = stage
        self.backend = backend
        self.ok = True
        self.meta = meta

    def set(
        self,
        *,
        backend: str | None = None,
        ok: bool | None = None,
        **extra: Any,
    ) -> "_SpanHandle":
        try:
            if backend is not None:
                self.backend = str(backend)
            if ok is not None:
                self.ok = bool(ok)
            if extra:
                self.meta.update(extra)
        except Exception:
            pass
        return self


class _Span:
    __slots__ = ("_handle", "_t0")

    def __init__(self, stage: str, backend: str = "", meta: dict[str, Any] | None = None):
        self._handle = _SpanHandle(str(stage or ""), str(backend or ""), dict(meta) if meta else {})
        self._t0 = 0.0

    def __enter__(self) -> _SpanHandle:
        try:
            self._t0 = time.perf_counter()
        except Exception:
            self._t0 = 0.0
        return self._handle

    def __exit__(self, exc_type, exc_val, exc_tb) -> bool:
        try:
            elapsed_ms = max(0.0, (time.perf_counter() - self._t0) * 1000.0)
            ok = self._handle.ok if exc_type is None else False
            if exc_type is not None and "error" not in self._handle.meta:
                self._handle.meta["error"] = getattr(exc_type, "__name__", str(exc_type))
            record(
                self._handle.stage,
                elapsed_ms,
                backend=self._handle.backend,
                ok=ok,
                meta=self._handle.meta,
            )
        except Exception:
            pass
        return False


class _NoopSpan:
    """No-op span returned by `safe_span()` if telemetry setup fails."""

    __slots__ = ()

    def set(self, **_kwargs: Any) -> "_NoopSpan":
        return self

    def __enter__(self) -> "_NoopSpan":
        return self

    def __exit__(self, exc_type, exc_val, exc_tb) -> bool:
        return False


def span(stage: str, *, backend: str = "", **meta: Any) -> _Span:
    """Context manager measuring elapsed milliseconds for a named stage."""
    return _Span(stage, backend=backend, meta=meta)


def safe_span(stage: str, *, backend: str = "", **meta: Any) -> _Span | _NoopSpan:
    """Never-raising wrapper around `span()` for one-line caller integration."""
    try:
        return span(stage, backend=backend, **meta)
    except Exception:
        return _NoopSpan()


def get_recent_events(
    limit: int | None = None,
    *,
    stage: str | None = None,
) -> list[dict[str, Any]]:
    """Return a snapshot list of recent telemetry events (oldest first)."""
    try:
        with _LOCK:
            items = list(_EVENTS)
        if stage is not None:
            items = [ev for ev in items if ev.get("stage") == stage]
        if limit is not None and limit >= 0:
            items = items[-limit:] if limit > 0 else []
        return [{**ev, "meta": dict(ev.get("meta") or {})} for ev in items]
    except Exception:
        return []


def _percentile(sorted_values: list[float], pct: float) -> float:
    if not sorted_values:
        return 0.0
    n = len(sorted_values)
    if n == 1:
        return float(sorted_values[0])
    pos = (n - 1) * (pct / 100.0)
    lo = int(pos)
    hi = min(lo + 1, n - 1)
    frac = pos - lo
    return sorted_values[lo] + (sorted_values[hi] - sorted_values[lo]) * frac


def summarize() -> dict[str, dict[str, Any]]:
    """Aggregate recent events grouped by stage/backend.

    Returns a JSON-serializable dict keyed by `"{stage}/{backend}"` (or `stage`
    when `backend` is empty), each containing:
    `stage`, `backend`, `count`, `p50_ms`, `p95_ms`, `max_ms`,
    `fallback_count`, and `last_private_mb`.
    """
    try:
        with _LOCK:
            snapshot = list(_EVENTS)

        groups: dict[tuple[str, str], list[dict[str, Any]]] = {}
        for ev in snapshot:
            key = (str(ev.get("stage") or ""), str(ev.get("backend") or ""))
            groups.setdefault(key, []).append(ev)

        summary: dict[str, dict[str, Any]] = {}
        for (stage_name, backend_name), evs in sorted(groups.items()):
            latencies = sorted(float(e.get("elapsed_ms", 0.0)) for e in evs)
            fallback_count = 0
            for e in evs:
                meta = e.get("meta") or {}
                if "fallback" in meta:
                    if bool(meta.get("fallback")):
                        fallback_count += 1
                elif "fallback" in backend_name.lower():
                    fallback_count += 1
            last_private_mb = float(evs[-1].get("private_mb", 0.0))
            group_key = f"{stage_name}/{backend_name}" if backend_name else stage_name
            summary[group_key] = {
                "stage": stage_name,
                "backend": backend_name,
                "count": len(evs),
                "p50_ms": round(_percentile(latencies, 50.0), 4),
                "p95_ms": round(_percentile(latencies, 95.0), 4),
                "max_ms": round(latencies[-1], 4),
                "fallback_count": fallback_count,
                "last_private_mb": round(last_private_mb, 3),
            }
        return summary
    except Exception:
        return {}


def _encode_bounded_summary(summary: dict[str, dict[str, Any]], max_bytes: int) -> bytes:
    """Serialize summary compactly and trim lowest-count entries if exceeding max_bytes."""
    raw = json.dumps(summary, ensure_ascii=False, separators=(",", ":"), default=str).encode("utf-8")
    if len(raw) <= max_bytes:
        return raw

    ordered = sorted(
        summary.items(),
        key=lambda item: (-int(item[1].get("count", 0)), -float(item[1].get("max_ms", 0.0)), item[0]),
    )
    bounded: dict[str, dict[str, Any]] = {}
    for key, val in ordered:
        candidate = dict(bounded)
        candidate[key] = val
        encoded = json.dumps(candidate, ensure_ascii=False, separators=(",", ":"), default=str).encode("utf-8")
        if len(encoded) <= max_bytes:
            bounded = candidate
        elif bounded:
            break
    if not bounded:
        return b"{}"
    return json.dumps(bounded, ensure_ascii=False, separators=(",", ":"), default=str).encode("utf-8")


def write_summary_json(path: str | os.PathLike[str], *, max_bytes: int = 4096) -> bool:
    """Atomically write compact `summarize()` JSON strictly bounded within `max_bytes`."""
    tmp_path: str | None = None
    try:
        limit = int(max_bytes)
        if limit < 2:
            return False
        target = os.fspath(path)
        if not target:
            return False
        parent = os.path.dirname(os.path.abspath(target))
        if parent and not os.path.exists(parent):
            os.makedirs(parent, exist_ok=True)

        payload = _encode_bounded_summary(summarize(), limit)
        if len(payload) > limit:
            payload = b"{}"

        with tempfile.NamedTemporaryFile(
            mode="wb",
            dir=parent or ".",
            prefix=".perf_summary_",
            suffix=".tmp",
            delete=False,
        ) as fh:
            tmp_path = fh.name
            fh.write(payload)
            fh.flush()
        os.replace(tmp_path, target)
        tmp_path = None
        return True
    except Exception:
        return False
    finally:
        if tmp_path is not None:
            try:
                os.unlink(tmp_path)
            except Exception:
                pass


def reset() -> None:
    """Clear all buffered telemetry events."""
    try:
        with _LOCK:
            _EVENTS.clear()
    except Exception:
        pass

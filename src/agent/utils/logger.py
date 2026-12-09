# -*- coding: utf-8 -*-
"""
基于 Python 标准库 logging 的轻量日志模块（替代 loguru，启动耗时 < 15 ms）。

控制台全量 DEBUG+ 输出（去 ANSI 转义符），同时按天写入 debug/backend_YYYY-MM-DD.log。
"""

from __future__ import annotations

from datetime import datetime, timedelta
import logging
from pathlib import Path
import re
import sys
import threading
from typing import Any

from utils.proj_path import DEBUG_DIR

_ANSI_ESCAPE_RE = re.compile(r"\x1b\[[0-9;]*[A-Za-z]")
_RETENTION_DAYS = 14
SUCCESS_LEVEL = 25
logging.addLevelName(SUCCESS_LEVEL, "OK")


def _strip_ansi(text: str) -> str:
    return _ANSI_ESCAPE_RE.sub("", text) if "\x1b" in text else text


def _format_message(message: Any, args: tuple[Any, ...], kwargs: dict[str, Any]) -> str:
    text = str(message)
    if args or kwargs:
        try:
            text = text.format(*args, **kwargs)
        except Exception:
            if args:
                try:
                    text = text % args
                except Exception:
                    text = f"{text} {args}"
    return _strip_ansi(text)


class _DailyBackendFileHandler(logging.Handler):
    """Lightweight daily rotating UTF-8 file handler with 14-day retention."""

    def __init__(self, log_dir: Path, retention_days: int = _RETENTION_DAYS) -> None:
        super().__init__(level=logging.DEBUG)
        self._log_dir = log_dir
        self._retention_days = retention_days
        self._lock = threading.Lock()
        self._current_date = ""
        self._stream = None
        self._pruned = False

    def _ensure_stream(self, now: datetime):
        day = now.strftime("%Y-%m-%d")
        if self._stream is not None and self._current_date == day:
            return self._stream
        if self._stream is not None:
            try:
                self._stream.close()
            except OSError:
                pass
            self._stream = None
        self._log_dir.mkdir(parents=True, exist_ok=True)
        if not self._pruned:
            self._pruned = True
            self._prune_old_logs(now)
        path = self._log_dir / f"backend_{day}.log"
        self._stream = path.open("a", encoding="utf-8", buffering=1)
        self._current_date = day
        return self._stream

    def _prune_old_logs(self, now: datetime) -> None:
        cutoff = now.date() - timedelta(days=self._retention_days)
        try:
            for item in self._log_dir.glob("backend_*.log*"):
                stem = item.name
                match = re.match(r"backend_(\d{4}-\d{2}-\d{2})\.log", stem)
                if not match:
                    continue
                try:
                    file_day = datetime.strptime(match.group(1), "%Y-%m-%d").date()
                except ValueError:
                    continue
                if file_day < cutoff:
                    try:
                        item.unlink()
                    except OSError:
                        pass
        except OSError:
            pass

    def emit(self, record: logging.LogRecord) -> None:
        try:
            now = datetime.fromtimestamp(record.created)
            msg = self.format(record)
            with self._lock:
                stream = self._ensure_stream(now)
                stream.write(msg + "\n")
        except Exception:
            self.handleError(record)

    def close(self) -> None:
        with self._lock:
            if self._stream is not None:
                try:
                    self._stream.close()
                except OSError:
                    pass
                self._stream = None
        super().close()


class _ConsoleFormatter(logging.Formatter):
    def format(self, record: logging.LogRecord) -> str:
        now = datetime.fromtimestamp(record.created)
        ts = f"{now:%H:%M:%S}.{int(record.msecs):03d}"
        lvl = record.levelname[:5].ljust(5)
        msg = _strip_ansi(record.getMessage())
        lines = msg.splitlines() or [""]
        formatted = [f"{ts} | {lvl} | {ln}" for ln in lines]
        if record.exc_info:
            exc_text = _strip_ansi(self.formatException(record.exc_info))
            for exc_ln in exc_text.splitlines():
                formatted.append(f"{ts} | {lvl} | {exc_ln}")
        return "\n".join(formatted)


class _FileFormatter(logging.Formatter):
    def format(self, record: logging.LogRecord) -> str:
        now = datetime.fromtimestamp(record.created)
        ts = f"{now:%Y-%m-%d %H:%M:%S}.{int(record.msecs):03d}"
        lvl = record.levelname.ljust(8)
        msg = _strip_ansi(record.getMessage())
        if record.exc_info:
            msg = f"{msg}\n{self.formatException(record.exc_info)}"
        return f"{ts} | {lvl} | {record.name}:{record.funcName}:{record.lineno} | {msg}"


class _HaaLogger:
    """Drop-in compatible subset of loguru's logger backed by stdlib logging."""

    def __init__(self) -> None:
        self._inner = logging.getLogger("haa.agent")
        self._inner.setLevel(logging.DEBUG)
        self._inner.propagate = False
        self._handlers: dict[int, logging.Handler] = {}
        self._next_id = 1
        self._install_default_handlers()

    def _install_default_handlers(self) -> None:
        self.remove()
        console = logging.StreamHandler(sys.stderr)
        console.setLevel(logging.DEBUG)
        console.setFormatter(_ConsoleFormatter())
        self._register_handler(console)

        file_handler = _DailyBackendFileHandler(DEBUG_DIR)
        file_handler.setFormatter(_FileFormatter())
        self._register_handler(file_handler)

    def _register_handler(self, handler: logging.Handler) -> int:
        hid = self._next_id
        self._next_id += 1
        self._handlers[hid] = handler
        self._inner.addHandler(handler)
        return hid

    def remove(self, handler_id: int | None = None) -> None:
        if handler_id is None:
            for h in list(self._handlers.values()):
                self._inner.removeHandler(h)
                try:
                    h.close()
                except Exception:
                    pass
            self._handlers.clear()
            return
        h = self._handlers.pop(handler_id, None)
        if h is not None:
            self._inner.removeHandler(h)
            try:
                h.close()
            except Exception:
                pass

    def add(self, sink: Any, level: str | int = "DEBUG", **_kwargs: Any) -> int:
        lvl = getattr(logging, level.upper(), logging.DEBUG) if isinstance(level, str) else int(level)
        if hasattr(sink, "write"):
            handler: logging.Handler = logging.StreamHandler(sink)
            handler.setFormatter(_ConsoleFormatter())
        else:
            path = Path(str(sink))
            path.parent.mkdir(parents=True, exist_ok=True)
            handler = logging.FileHandler(path, encoding="utf-8")
            handler.setFormatter(_FileFormatter())
        handler.setLevel(lvl)
        return self._register_handler(handler)

    def _log(self, level: int, message: Any, args: tuple[Any, ...], kwargs: dict[str, Any], exc_info: Any = False) -> None:
        text = _format_message(message, args, kwargs)
        self._inner.log(level, "%s", text, exc_info=exc_info, stacklevel=3)

    def trace(self, message: Any, *args: Any, **kwargs: Any) -> None:
        self._log(logging.DEBUG, message, args, kwargs)

    def debug(self, message: Any, *args: Any, **kwargs: Any) -> None:
        self._log(logging.DEBUG, message, args, kwargs)

    def info(self, message: Any, *args: Any, **kwargs: Any) -> None:
        self._log(logging.INFO, message, args, kwargs)

    def success(self, message: Any, *args: Any, **kwargs: Any) -> None:
        self._log(SUCCESS_LEVEL, message, args, kwargs)

    def warning(self, message: Any, *args: Any, **kwargs: Any) -> None:
        self._log(logging.WARNING, message, args, kwargs)

    def error(self, message: Any, *args: Any, **kwargs: Any) -> None:
        self._log(logging.ERROR, message, args, kwargs)

    def critical(self, message: Any, *args: Any, **kwargs: Any) -> None:
        self._log(logging.CRITICAL, message, args, kwargs)

    def exception(self, message: Any, *args: Any, **kwargs: Any) -> None:
        self._log(logging.ERROR, message, args, kwargs, exc_info=True)


logger = _HaaLogger()

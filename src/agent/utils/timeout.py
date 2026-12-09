from contextlib import contextmanager
import time
from .logger import logger


class TimeoutUtils:
    _monitoring_tasks = {}
    DEFAULT_TIMEOUT = 300

    @classmethod
    def check_timeout(cls, task_name: str, timeout: int = DEFAULT_TIMEOUT) -> bool:
        now = time.time()

        if task_name not in cls._monitoring_tasks:
            cls._monitoring_tasks[task_name] = now
            logger.debug(f"开始监控任务: {task_name}, 超时时间: {timeout}秒")
            return False

        elapsed = now - cls._monitoring_tasks[task_name]
        if elapsed > timeout:
            logger.error(f"任务 {task_name} Agent 错误! 已耗时: {elapsed:.2f}秒")
            return True

        return False

    @classmethod
    def stop_monitoring(cls, task_name: str):
        """取消任务计时"""
        if task_name in cls._monitoring_tasks:
            del cls._monitoring_tasks[task_name]
            logger.debug(f"已停止监控任务: {task_name}")

    @classmethod
    @contextmanager
    def monitor(cls, task_name: str, timeout: int = DEFAULT_TIMEOUT):
        """确保任意退出路径均停止任务计时。"""
        timed_out = cls.check_timeout(task_name, timeout)
        try:
            yield timed_out
        finally:
            cls.stop_monitoring(task_name)


timeout_mgr = TimeoutUtils

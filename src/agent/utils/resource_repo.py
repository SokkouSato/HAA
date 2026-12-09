"""Lazy-cached resource and localization repository for MAH."""

from __future__ import annotations

from copy import deepcopy
from typing import Any

from utils import data_io, proj_path


FILTER_MARKERS: dict[str, tuple[str, str, str, str]] = {
    "jp": ("フィルタ", "全フィルタ解除", "OK", "装備可能のみ"),
    "cn": ("筛选", "解除所有筛选", "确定", "只能装备"),
    "tw": ("篩選", "解除所有篩選", "OK", "只能裝備"),
    "en": ("Filter", "Reset Filter", "OK", "Can be Equipped only"),
}

CONFIRM_BACK_MARKERS: dict[str, list[str]] = {
    "jp": ["OK", "戻る"],
    "cn": ["确定", "返回"],
    "tw": ["OK", "返回"],
    "en": ["OK", "Back"],
}

WEEKLY_MISSION_TEMPLATES: dict[str, dict[str, dict[str, Any]]] = {
    "cn": {
        "显示支援者组队画面": {"current": 0, "target": 1, "completed": False},
        "完成攻略3次地城": {"current": 0, "target": 3, "completed": False},
        "累计消耗100点体力": {"current": 0, "target": 100, "completed": False},
        "累计消耗300点体力": {"current": 0, "target": 300, "completed": False},
        "累计消耗450点体力": {"current": 0, "target": 450, "completed": False},
        "累计打倒60个敌人": {"current": 0, "target": 60, "completed": False},
        "累计打倒100个敌人": {"current": 0, "target": 100, "completed": False},
        "完成5次任务": {"current": 0, "target": 5, "completed": False},
        "完成10次任务": {"current": 0, "target": 10, "completed": False},
        "完成每周任务9个": {"current": 0, "target": 9, "completed": False},
    },
    "jp": {
        "サポート編成画面を表示する": {"current": 0, "target": 1, "completed": False},
        "ダンジョンを3回クリアする": {"current": 0, "target": 3, "completed": False},
        "スタミナを累計100消費する": {"current": 0, "target": 100, "completed": False},
        "スタミナを累計300消費する": {"current": 0, "target": 300, "completed": False},
        "スタミナを累計450消費する": {"current": 0, "target": 450, "completed": False},
        "エネミーを累計60体倒す": {"current": 0, "target": 60, "completed": False},
        "エネミーを累計100体倒す": {"current": 0, "target": 100, "completed": False},
        "クエストを5回クリアする": {"current": 0, "target": 5, "completed": False},
        "クエストを10回クリアする": {"current": 0, "target": 10, "completed": False},
        "ウィークリーミッションを9個クリアする": {"current": 0, "target": 9, "completed": False},
    },
    "tw": {
        "顯示協助者編組畫面": {"current": 0, "target": 1, "completed": False},
        "完成攻略3次地城": {"current": 0, "target": 3, "completed": False},
        "累計消費100點體力": {"current": 0, "target": 100, "completed": False},
        "累計消費300點體力": {"current": 0, "target": 300, "completed": False},
        "累計消費450點體力": {"current": 0, "target": 450, "completed": False},
        "累計打倒60個敵人": {"current": 0, "target": 60, "completed": False},
        "累計打倒100個敵人": {"current": 0, "target": 100, "completed": False},
        "完成5次任務": {"current": 0, "target": 5, "completed": False},
        "完成10次任務": {"current": 0, "target": 10, "completed": False},
        "完成每周任務9個": {"current": 0, "target": 9, "completed": False},
    },
    "en": {
        "Display the Change Support Member screen.": {"current": 0, "target": 1, "completed": False},
        "Clear 3 dungeon quests": {"current": 0, "target": 3, "completed": False},
        "Use 100 stamina points": {"current": 0, "target": 100, "completed": False},
        "Use 300 stamina points": {"current": 0, "target": 300, "completed": False},
        "Use 450 stamina points": {"current": 0, "target": 450, "completed": False},
        "Defeat 60 enemies": {"current": 0, "target": 60, "completed": False},
        "Defeat 100 enemies": {"current": 0, "target": 100, "completed": False},
        "Clear 5 quests": {"current": 0, "target": 5, "completed": False},
        "Clear 10 quests": {"current": 0, "target": 10, "completed": False},
        "Clear 9 weekly missions": {"current": 0, "target": 9, "completed": False},
    },
}


class ResourceRepository:
    """Lazy-cached accessor for static UI / Character / AR / localization dictionaries."""

    def __init__(self) -> None:
        self._cache: dict[str, dict] = {}

    def _load_once(self, key: str, path_attr: str) -> dict:
        if key not in self._cache:
            target = getattr(proj_path, path_attr, None)
            loaded = data_io.read_data(target) if target is not None else None
            self._cache[key] = loaded if isinstance(loaded, dict) else {}
        return self._cache[key]

    def get_ui_data(self) -> dict:
        return self._load_once("ui", "UI_FILE")

    def get_char_data(self) -> dict:
        return self._load_once("char", "CHAR_FILE")

    def get_char_lowstar_data(self) -> dict:
        return self._load_once("char_lowstar", "CHAR_LOWSTAR_FILE")

    def get_ar_data(self) -> dict:
        return self._load_once("ar", "AR_FILE")

    @staticmethod
    def get_weekly_template(lang: str) -> dict | None:
        tpl = WEEKLY_MISSION_TEMPLATES.get(lang)
        return deepcopy(tpl) if tpl is not None else None

    @staticmethod
    def get_confirm_back_markers(lang: str) -> list[str] | None:
        markers = CONFIRM_BACK_MARKERS.get(lang)
        return list(markers) if markers is not None else None

    @staticmethod
    def get_filter_markers(lang: str) -> tuple[str, str, str, str] | None:
        return FILTER_MARKERS.get(lang)

    def clear_cache(self) -> None:
        self._cache.clear()


resource_repo = ResourceRepository()

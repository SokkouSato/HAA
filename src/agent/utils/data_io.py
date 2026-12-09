from glob import escape
from pathlib import Path
import json
import tempfile
import time
import os
import shutil
try:
    from . import proj_path, logger
except ImportError:
    from utils import proj_path, logger

# 使用统一的路径管理模块
CONFIG_FILE = proj_path.CONFIG_FILE
STATE_FILE = getattr(proj_path, "STATE_FILE", str(proj_path.DATA_DIR / "state.json"))
CHAR_FILE = proj_path.CHAR_FILE
APP_CONFIG_SECTION = "HAA"
LEGACY_APP_CONFIG_SECTIONS = ("MAH",)
_JSON_CACHE: dict[str, dict] = {}
_STATIC_INDEX_FILES = {
    str(Path(p).resolve())
    for p in (
        getattr(proj_path, "CHAR_FILE", ""),
        getattr(proj_path, "CHAR_LOWSTAR_FILE", ""),
        getattr(proj_path, "AR_FILE", ""),
        getattr(proj_path, "UI_FILE", ""),
    )
    if p
}


class IOUtils:
    @staticmethod
    def read_cached_json(file_path: str) -> dict:
        """读取并缓存只读静态 JSON（index/UI/combat 预设），避免重复磁盘 I/O。"""
        if not file_path:
            return {}
        key = str(Path(file_path).resolve())
        cached = _JSON_CACHE.get(key)
        if cached is not None:
            return cached
        data = IOUtils.read_data(file_path)
        if isinstance(data, dict) and data:
            _JSON_CACHE[key] = data
        return data if isinstance(data, dict) else {}
    @staticmethod
    def _atomic_write_json(file_path: str, data: dict) -> bool:
        target = Path(file_path)
        target.parent.mkdir(parents=True, exist_ok=True)
        fd, tmp_path = tempfile.mkstemp(
            prefix=f".{target.name}.",
            suffix=".tmp",
            dir=str(target.parent),
        )
        try:
            with os.fdopen(fd, "w", encoding="utf-8") as f:
                json.dump(data, f, ensure_ascii=False, indent=4)
                f.flush()
                os.fsync(f.fileno())
            os.replace(tmp_path, target)
            return True
        except Exception:
            try:
                if os.path.exists(tmp_path):
                    os.unlink(tmp_path)
            except OSError:
                pass
            raise

    @staticmethod
    def read_data(file_path: str = None) -> dict:
        """
        读取数据文件
        file_path: 文件路径，如果为None则使用默认的 STATE_FILE
        """
        if file_path is None:
            file_path = STATE_FILE

        resolved = str(Path(file_path).resolve())
        if resolved in _STATIC_INDEX_FILES and resolved in _JSON_CACHE:
            return _JSON_CACHE[resolved]

        is_state_file = resolved == str(Path(STATE_FILE).resolve())

        try:
            if not os.path.exists(file_path):
                if is_state_file:
                    if not proj_path.DATA_DIR.exists():
                        proj_path.DATA_DIR.mkdir(parents=True, exist_ok=True)
                        logger.info("data 文件夹已创建")
                    logger.info(f"状态文件不存在: {file_path}，正在创建默认文件")
                    IOUtils._atomic_write_json(file_path, {})
                elif resolved in _STATIC_INDEX_FILES:
                    logger.debug(f"可选索引文件不存在，跳过: {file_path}")
                    _JSON_CACHE[resolved] = {}
                else:
                    logger.error(f"文件不存在: {file_path}")
                return {}

            with open(file_path, "r", encoding="utf-8") as f:
                logger.debug(f"正在读取文件: {file_path}...")
                data = json.load(f)
                result = data if isinstance(data, dict) else {}
                if resolved in _STATIC_INDEX_FILES:
                    _JSON_CACHE[resolved] = result
                return result
        except (json.JSONDecodeError, FileNotFoundError, OSError) as e:
            # 绝不静默清空已有配置文件；状态文件损坏也只返回空字典并在写入时原子替换
            logger.error(f"读取文件失败 {file_path}: {e}")
            return {}

    @staticmethod
    def write_data(data: dict, file_path: str = None):
        """
        原子写入数据文件
        file_path: 文件路径，如果为None则使用默认的 STATE_FILE
        """
        if file_path is None:
            file_path = STATE_FILE

        logger.debug(f"正在写入文件: {file_path}...")
        return IOUtils._atomic_write_json(file_path, data)

    @staticmethod
    def _read_json_dict(file_path: str):
        if not os.path.exists(file_path):
            return None
        try:
            with open(file_path, "r", encoding="utf-8") as f:
                data = json.load(f)
            return data if isinstance(data, dict) else {}
        except (json.JSONDecodeError, OSError) as e:
            logger.error(f"读取文件失败: {file_path}, {e}")
            return None

    @staticmethod
    def read_config_data():
        data = IOUtils._read_json_dict(CONFIG_FILE)
        return {} if data is None and not os.path.exists(CONFIG_FILE) else data

    @staticmethod
    def _extract_section_dict(root: dict | None) -> dict | None:
        if not isinstance(root, dict):
            return None
        for sec in (APP_CONFIG_SECTION, *LEGACY_APP_CONFIG_SECTIONS):
            if isinstance(root.get(sec), dict):
                return dict(root[sec])
        return None

    @staticmethod
    def _read_state_root() -> dict | None:
        if os.path.exists(STATE_FILE):
            data = IOUtils._read_json_dict(STATE_FILE)
            if data is None:
                return None
            # 兼容历史空文件 `{}`：若已有旧 config/config.json["HAA"/"MAH"]，只读迁移一次
            if not data and os.path.exists(CONFIG_FILE):
                legacy = IOUtils._read_json_dict(CONFIG_FILE)
                sec_data = IOUtils._extract_section_dict(legacy)
                if sec_data is not None:
                    return {APP_CONFIG_SECTION: sec_data}
            return data
        if os.path.exists(CONFIG_FILE):
            legacy = IOUtils._read_json_dict(CONFIG_FILE)
            sec_data = IOUtils._extract_section_dict(legacy)
            if sec_data is not None:
                return {APP_CONFIG_SECTION: sec_data}
        return {}

    @staticmethod
    def read_app_state(key: str = None, default=None):
        state_root = IOUtils._read_state_root()
        if state_root is None:
            return default if key is not None else {}
        app_state = IOUtils._extract_section_dict(state_root)
        if not isinstance(app_state, dict):
            app_state = {}
        if key is None:
            return app_state
        return app_state.get(key, default)

    @staticmethod
    def write_app_state(key: str, value):
        state_root = IOUtils._read_state_root()
        if state_root is None:
            return False
        app_state = IOUtils._extract_section_dict(state_root)
        if not isinstance(app_state, dict):
            app_state = {}
        app_state[key] = value
        state_root[APP_CONFIG_SECTION] = app_state
        return IOUtils.write_data(state_root, STATE_FILE)

    @staticmethod
    def set_to_completed():
        missions = IOUtils.read_app_state("weekly_missions", {})
        if not isinstance(missions, dict):
            missions = {}
        for mission, progress in missions.items():
            if isinstance(progress, dict):
                progress["completed"] = True
                progress["current"] = progress.get("target", progress.get("current", 0))
                logger.info(f"任务 {mission} 已标记为完成")
        IOUtils.write_app_state("weekly_missions", missions)
        return True
    
    @staticmethod
    def find_target_files(root_path: Path, target_file: str) -> dict:
        """
        查找目标文件并按 mtime 缓存解析结果。优先搜索用户 data/auto_combat，未命中时回退至内置 assets/data/auto_combat。
        """
        if not target_file:
            logger.info("未指定要搜索的目标文件")
            return None

        target_clean = str(target_file).strip().replace("\\", "/")
        roots: list[Path] = []
        if root_path is not None:
            roots.append(Path(root_path))
        user_dir = getattr(proj_path, "DATA_DIR", None)
        if user_dir is not None:
            cand = Path(user_dir) / "auto_combat"
            if cand not in roots:
                roots.insert(0, cand)
        project_root = getattr(proj_path, "PROJECT_ROOT", None)
        if project_root is not None:
            builtin_dir = Path(project_root) / "assets" / "data" / "auto_combat"
            if builtin_dir not in roots:
                roots.append(builtin_dir)

        matched_file: Path | None = None
        for r in roots:
            if not r.exists():
                continue
            direct = r / target_clean
            if direct.is_file():
                matched_file = direct
                break
            files = [p for p in r.rglob(escape(Path(target_clean).name)) if p.is_file()]
            if len(files) == 1:
                matched_file = files[0]
                break
            if len(files) > 1:
                logger.info(f"在 {r} 中找到 {len(files)} 个同名文件 {target_clean}，尝试精确路径匹配")
                for f in files:
                    if f.relative_to(r).as_posix().lower() == target_clean.lower():
                        matched_file = f
                        break
                if matched_file is not None:
                    break

        if matched_file is None:
            logger.info(f"未找到目标配置文件: {target_clean}")
            return None

        stat = matched_file.stat()
        if stat.st_size == 0:
            logger.info(f"找到的文件为空: {matched_file}")
            return None

        cache_key = f"{matched_file.resolve()}::{stat.st_mtime_ns}"
        cached = _JSON_CACHE.get(cache_key)
        if cached is not None:
            return cached

        try:
            with open(matched_file, "r", encoding="utf-8") as f:
                output = json.load(f)
        except json.JSONDecodeError as e:
            logger.info(f"JSON解析失败 {matched_file}: {e}")
            return None
        if isinstance(output, dict):
            _JSON_CACHE[cache_key] = output
        return output

    # 格式化OCR内容并输出到文件
    @staticmethod
    def organize_ocr_log(node_name: str, _reco_detail):
        raw_log = str(_reco_detail)
        chunks = []
        i = 0
        depth = 0
        if ", raw_detail" in raw_log:
            raw_log = raw_log.split(", raw_detail")[0]
        while i < len(raw_log):
            char = raw_log[i]
            # 进入括号：深度+1，针对顶层列表执行内部换行缩进
            if char in "([":
                depth += 1
                if depth <= 2:
                    chunks.append(char + "\n" + "      " * depth)
                else:
                    chunks.append(char)
            # 退出括号：深度-1，回位换行
            elif char in ")]":
                if depth <= 2:
                    chunks.append("\n" + "      " * (depth - 1) + char)
                else:
                    chunks.append(char)
                depth -= 1
            # 逗号分割：仅在顶层深度（1或2）处触发分割换行
            elif char == "," and depth <= 2:
                chunks.append(",\n" + "      " * depth)
            else:
                chunks.append(char)

            # 修复 Bug：先添加字符，再独立判断是否跳过紧随其后的空格
            if i + 1 < len(raw_log) and raw_log[i + 1] == " ":
                i += 1
            i += 1
        organized_log = "".join(chunks)

        logger.info("OCR 日志已整理完成")

        debug_dir = proj_path.DEBUG_DIR
        if not debug_dir.exists():
            debug_dir.mkdir(parents=True, exist_ok=True)
            logger.info("debug 文件夹不存在，正在创建...")

        with (debug_dir / "ocr_detail.log").open("a", encoding="utf-8") as f:
            f.write(time.strftime("[%Y-%m-%d %H:%M:%S]", time.localtime(time.time())))
            f.write("\n")
            f.write(node_name)
            f.write(":\n")
            f.write(organized_log.strip())
            f.write("\n")
            logger.info("ocr_detail.log 已写入")

        return organized_log

    @staticmethod
    def clear_folder(folder_path: str) -> None:
        folder = Path(folder_path)
        if not folder.exists():
            return  # 路径不存在，直接跳过，不删除
        for item in folder.iterdir():
            if item.is_dir():
                shutil.rmtree(item)
            else:
                item.unlink()


data_io = IOUtils

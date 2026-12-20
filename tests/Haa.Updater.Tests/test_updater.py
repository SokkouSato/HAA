"""HAA-Updater（C# 外部更新器）持久回归测试。

只使用 Python 标准库（unittest / subprocess / zipfile / ctypes）驱动由 `dotnet` 运行的
C# 更新器 `HAA-Updater/bin/Release/net10.0/HAA.Updater.dll`：不调用任何 PowerShell，
不依赖 Qt、BAT 或旧版兼容兜底。

覆盖：
  * 完整更新（含 260+ 深路径的新增/修改/删除、用户数据保留、pending/work/backup 清理）
  * 真实文件锁（运行中的可执行文件）→ 回滚失败 → 保留本次备份并在失败标记里给出路径
  * 回滚成功 → 删除本次备份；下一次成功更新清理上一次保留的备份
  * 路径逃逸（9 种）+ OTA 删除清单逃逸
  * 受保护用户数据（删除 config/未受管预设、写入 config/data/state/debug）
  * 混用 `HAA/` 前缀与根相对路径必须拒绝
  * 纯 `HAA/` 前缀包（含顶层 `HAA/` 目录条目，7-Zip/Compress-Archive 的形态）必须安装成功
  * 另一 HAA 实例持有 `Global\\HAA_INSTANCE_MUTEX` 时的守卫
  * 安装树内的重解析点（junction）拒绝
  * OTA（受管下载清理、真实 relaunch、深路径增删改）
  * 宿主拓扑：更新器从 `update/runner-*` 运行，陈旧 runner 被清理、当前 runner 保留
  * 结果标记：启动时清除上次遗留的成功/失败标记，失败不得留下成功标记

运行：
    .venv\\Scripts\\python.exe -m unittest discover -s HAA-Updater.Tests -v
或：
    .venv\\Scripts\\python.exe HAA-Updater.Tests\\test_updater.py -v
"""

from __future__ import annotations

import contextlib
import ctypes
import hashlib
import os
import shutil
import subprocess
import sys
import time
import unittest
import uuid
import zipfile
from ctypes import wintypes
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
DOTNET = REPO_ROOT / ".tools" / "dotnet" / "dotnet.exe"
UPDATER_DLL = REPO_ROOT / "src" / "Haa.Updater" / "bin" / "Release" / "net10.0" / "HAA.Updater.dll"
UPDATER_OUTPUT_DIR = UPDATER_DLL.parent
FIXTURE_ROOT = Path(__file__).resolve().parent / ".fixture"
SYSTEM_ROOT = Path(os.environ.get("SystemRoot", r"C:\Windows"))

# 中性的深路径 fixture：安装树内的绝对长度 > 260，更新器解压工作目录下 > 340。
DEEP_ROOT = (
    "runtime/python/Lib/site-packages/haa_deep_path_fixture/nested/resource/"
    "objects-RelWithDebInfo/HaaDeepPathFixturePrivate_resources_1/.cache/rcc"
)
DEEP_MANAGED = DEEP_ROOT + "/qrc_qmake_Qt_labs_assetdownloader_init.cpp.obj.nested-decode-cache-entry.json"
DEEP_NEW = (
    DEEP_ROOT
    + "/qrc_qmake_Qt_labs_assetdownloader_init.cpp.obj.nested-decode-cache-entry.extra"
    + "/partial-translation-bundle.pak"
)
DEEP_REMOVED = (
    DEEP_ROOT
    + "/qrc_qmake_Qt_labs_assetdownloader_init.cpp.obj.nested-decode-cache-entry.outdated"
    + "/legacy-cache-entry.json"
)
DEEP_OTA_TARGET = (
    DEEP_ROOT
    + "/qrc_qmake_Qt_labs_assetdownloader_init.cpp.obj.nested-decode-cache-entry.deeper"
    + "/extra-segment-for-maximal-depth/resource-bundle.pak"
)

CONFIG_KEEP = "keep-config"
PRESET_KEEP = "keep-preset"

KERNEL32 = ctypes.WinDLL("kernel32", use_last_error=True)
KERNEL32.CreateMutexW.argtypes = [wintypes.LPVOID, wintypes.BOOL, wintypes.LPCWSTR]
KERNEL32.CreateMutexW.restype = wintypes.HANDLE
KERNEL32.ReleaseMutex.argtypes = [wintypes.HANDLE]
KERNEL32.ReleaseMutex.restype = wintypes.BOOL
KERNEL32.CloseHandle.argtypes = [wintypes.HANDLE]
KERNEL32.CloseHandle.restype = wintypes.BOOL
ERROR_ALREADY_EXISTS = 183


# ---------------------------------------------------------------- 文件系统辅助


def long_path(path) -> str:
    """返回 `\\\\?\\` 形式，绕过 MAX_PATH（深路径断言用）。"""
    text = os.fspath(path)
    if text.startswith("\\\\?\\"):
        return text
    text = os.path.abspath(text)
    if text.startswith("\\\\"):
        return "\\\\?\\UNC\\" + text[2:]
    return "\\\\?\\" + text


def write_text(path, text: str) -> None:
    target = Path(path)
    os.makedirs(long_path(target.parent), exist_ok=True)
    with open(long_path(target), "w", encoding="utf-8", newline="") as handle:
        handle.write(text)


def read_text(path) -> str | None:
    target = long_path(path)
    if not os.path.isfile(target):
        return None
    with open(target, "r", encoding="utf-8") as handle:
        return handle.read()


def file_exists(path) -> bool:
    return os.path.isfile(long_path(path))


def dir_exists(path) -> bool:
    return os.path.isdir(long_path(path))


def sha256_of(path) -> str:
    digest = hashlib.sha256()
    with open(long_path(path), "rb") as handle:
        for chunk in iter(lambda: handle.read(1 << 20), b""):
            digest.update(chunk)
    return digest.hexdigest()


def remove_tree(path) -> None:
    target = long_path(path)
    if not os.path.isdir(target):
        return

    def _retry(func, failed, _exc):
        try:
            os.chmod(failed, 0o700)
            func(failed)
        except OSError:
            pass

    if sys.version_info >= (3, 12):
        shutil.rmtree(target, onexc=_retry)
    else:  # pragma: no cover - 兼容旧解释器
        shutil.rmtree(target, onerror=_retry)


# ---------------------------------------------------------------- 包构造


def make_package(destination, entries, prefix: str = "") -> Path:
    """用 zipfile 直接构造更新包；条目名称完全可控（含恶意名与深路径）。

    `entries` 为 (名称, 文本) 序列；名称为空文本时写入零字节条目（目录条目用 `HAA/`）。
    """
    target = Path(destination)
    os.makedirs(long_path(target.parent), exist_ok=True)
    if target.exists():
        target.unlink()
    with zipfile.ZipFile(target, "w", zipfile.ZIP_DEFLATED) as archive:
        for name, text in entries:
            info = zipfile.ZipInfo(prefix + name)
            info.compress_type = zipfile.ZIP_DEFLATED
            archive.writestr(info, text or "")
    return target


def full_filelist(include_deep_new: bool) -> str:
    names = [
        "HAA.exe",
        "HAA.dll",
        "HAA.runtimeconfig.json",
        "new-file.txt",
        "MAH-GUI-Preview/data/auto_combat/default/default.json",
        DEEP_MANAGED,
    ]
    if include_deep_new:
        names.append(DEEP_NEW)
    return "\n".join(names) + "\n"


def full_entries(version: str, include_deep_new: bool = True):
    entries = [
        ("HAA.exe", version),
        ("HAA.dll", version),
        ("HAA.runtimeconfig.json", "{}"),
        ("new-file.txt", version),
        ("MAH-GUI-Preview/data/auto_combat/default/default.json", version),
        (DEEP_MANAGED, "deep-" + version),
        ("filelist.txt", full_filelist(include_deep_new)),
    ]
    if include_deep_new:
        entries.append((DEEP_NEW, "deep-" + version))
    return entries


# ---------------------------------------------------------------- 测试基类


class UpdaterTestCase(unittest.TestCase):
    """每个测试方法使用独立的隔离安装树与包目录。"""

    def setUp(self) -> None:
        self.assertTrue(DOTNET.is_file(), f"找不到 dotnet：{DOTNET}")
        self.assertTrue(UPDATER_DLL.is_file(), f"更新器未构建：{UPDATER_DLL}（先运行 dotnet build -c Release）")
        self.case_dir = FIXTURE_ROOT / ("case-" + uuid.uuid4().hex)
        self.install = self.case_dir / "install"
        self.packages = self.case_dir / "packages"
        os.makedirs(long_path(self.install), exist_ok=True)
        os.makedirs(long_path(self.packages), exist_ok=True)
        self._processes = []
        self.create_install_v1()

    def tearDown(self) -> None:
        for process in self._processes:
            with contextlib.suppress(Exception):
                if process.poll() is None:
                    process.kill()
                    process.wait(timeout=10)
        with contextlib.suppress(Exception):
            remove_tree(self.case_dir)

    # ------------------------------------------------------------ fixture

    def create_install_v1(self) -> None:
        """v1 隔离安装树：受管文件、受保护用户数据、未受管预设与三条 260+ 深路径。"""
        filelist = "\n".join(
            [
                "HAA.exe",
                "HAA.dll",
                "HAA.runtimeconfig.json",
                "old-file.txt",
                "MAH-GUI-Preview/data/auto_combat/default/default.json",
                DEEP_MANAGED,
                DEEP_REMOVED,
            ]
        )
        write_text(self.install / "HAA.exe", "v1")
        write_text(self.install / "HAA.dll", "v1")
        write_text(self.install / "HAA.runtimeconfig.json", "{}")
        write_text(self.install / "old-file.txt", "remove-me")
        write_text(self.install / "filelist.txt", filelist + "\n")
        write_text(self.install / "config" / "update-pending.json", "{}")
        write_text(self.install / "MAH-GUI-Preview" / "config" / "user.json", CONFIG_KEEP)
        write_text(self.install / "MAH-GUI-Preview" / "data" / "auto_combat" / "default" / "default.json", "v1")
        write_text(self.install / "MAH-GUI-Preview" / "data" / "auto_combat" / "user.json", PRESET_KEEP)
        write_text(self.install / DEEP_MANAGED, "deep-v1")
        write_text(self.install / DEEP_REMOVED, "deep-remove-me")
        self.assertTrue(file_exists(self.install / DEEP_MANAGED), "v1 深路径 fixture 写入失败")

    def reset_install_baseline(self) -> None:
        """恢复到"完整更新 v2 之后"的基线（回滚分支测试后继续断言用）。"""
        write_text(self.install / "HAA.exe", "v2")
        write_text(self.install / "HAA.dll", "v2")
        write_text(self.install / "HAA.runtimeconfig.json", "{}")
        write_text(self.install / "filelist.txt", full_filelist(True))
        write_text(self.install / "new-file.txt", "v2")
        write_text(self.install / "MAH-GUI-Preview" / "config" / "user.json", CONFIG_KEEP)
        write_text(self.install / "MAH-GUI-Preview" / "data" / "auto_combat" / "default" / "default.json", "v2")
        write_text(self.install / "MAH-GUI-Preview" / "data" / "auto_combat" / "user.json", PRESET_KEEP)
        write_text(self.install / DEEP_MANAGED, "deep-v2")
        write_text(self.install / DEEP_NEW, "deep-v2")
        for stale in ("old-file.txt", DEEP_REMOVED):
            target = long_path(self.install / stale)
            if os.path.isfile(target):
                os.unlink(target)

    # ------------------------------------------------------------ 运行更新器

    def run_updater(self, package, package_type: str, tag: str, relaunch=None, updater=None, cwd=None):
        dll = Path(updater) if updater else UPDATER_DLL
        success_file = self.install / "update" / f"{tag}-success.txt"
        failure_file = self.install / "update" / f"{tag}-failure.txt"
        relaunch_executable = Path(relaunch) if relaunch else (self.case_dir / "missing-relaunch.exe")
        arguments = [
            str(DOTNET),
            str(dll),
            "--ParentProcessId",
            "999999",
            "--RootDirectory",
            str(self.install),
            "--PackagePath",
            str(package),
            "--SuccessFile",
            str(success_file),
            "--FailureFile",
            str(failure_file),
            "--RelaunchExecutable",
            str(relaunch_executable),
            "--PackageType",
            package_type,
        ]
        completed = subprocess.run(
            arguments,
            cwd=str(cwd or REPO_ROOT),
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=180,
        )
        return {
            "exit": completed.returncode,
            "stdout": completed.stdout or "",
            "stderr": completed.stderr or "",
            "output": ((completed.stdout or "") + (completed.stderr or "")).strip(),
            "success_file": success_file,
            "failure_file": failure_file,
        }

    def first_line(self, result) -> str:
        for line in result["output"].splitlines():
            if line.strip():
                return line.strip()
        return ""

    # ------------------------------------------------------------ 断言辅助

    def assert_file_text(self, relative: str, expected: str, message: str) -> None:
        actual = read_text(self.install / relative)
        self.assertIsNotNone(actual, f"{message}：缺少文件 {relative}")
        self.assertEqual(expected, actual, f"{message}：{relative}")

    def assert_file_gone(self, relative: str, message: str) -> None:
        self.assertFalse(file_exists(self.install / relative), f"{message}：{relative} 仍存在")

    def update_subdirectories(self, pattern: str):
        update_root = self.install / "update"
        if not dir_exists(update_root):
            return []
        return sorted(
            update_root / entry
            for entry in os.listdir(long_path(update_root))
            if dir_exists(update_root / entry) and Path(entry).match(pattern)
        )

    def assert_no_update_dirs(self, pattern: str, message: str) -> None:
        remaining = self.update_subdirectories(pattern)
        self.assertEqual([], [entry.name for entry in remaining], message)

    # ------------------------------------------------------------ 锁 / 互斥量

    @contextlib.contextmanager
    def locked_running_executable(self):
        """把一个真实可执行文件复制成 install/HAA.exe 并运行，形成真正的映像文件锁。"""
        copy_path = self.install / "HAA.exe"
        shutil.copy2(SYSTEM_ROOT / "System32" / "cmd.exe", long_path(copy_path))
        process = subprocess.Popen(
            [str(copy_path), "/c", "ping -n 600 127.0.0.1 >nul"],
            stdin=subprocess.DEVNULL,
            stdout=subprocess.DEVNULL,
            stderr=subprocess.DEVNULL,
        )
        self._processes.append(process)
        try:
            deadline = time.time() + 10
            locked = False
            while time.time() < deadline:
                self.assertIsNone(process.poll(), "锁进程启动后立即退出")
                try:
                    with open(long_path(copy_path), "r+b"):
                        pass
                except PermissionError:
                    locked = True
                    break
                time.sleep(0.1)
            self.assertTrue(locked, "隔离副本没有被真实锁定（仍可写入）")
            yield process
        finally:
            if process.poll() is None:
                process.kill()
                with contextlib.suppress(Exception):
                    process.wait(timeout=10)
            deadline = time.time() + 10
            while time.time() < deadline:
                try:
                    with open(long_path(copy_path), "r+b"):
                        break
                except PermissionError:
                    time.sleep(0.1)

    @contextlib.contextmanager
    def instance_mutex_held(self):
        """以当前进程持有宿主使用的全局实例互斥量。"""
        handle = KERNEL32.CreateMutexW(None, True, "Global\\HAA_INSTANCE_MUTEX")
        self.assertTrue(handle, f"CreateMutexW 失败：{ctypes.WinError(ctypes.get_last_error())}")
        already_exists = ctypes.get_last_error() == ERROR_ALREADY_EXISTS
        try:
            yield not already_exists
        finally:
            KERNEL32.ReleaseMutex(handle)
            KERNEL32.CloseHandle(handle)

    # ------------------------------------------------------------ 公共场景

    def apply_full_v2(self):
        package = make_package(self.packages / "full-v2.zip", full_entries("v2"))
        return self.run_updater(package, "full", "full")

    def write_ota(self, name: str, entries, tag: str, relaunch=None):
        package = make_package(self.packages / name, entries)
        return self.run_updater(package, "ota", tag, relaunch=relaunch)


# ---------------------------------------------------------------- 测试


class FullUpdateTests(UpdaterTestCase):
    def test_full_update_installs_deep_paths_and_preserves_user_data(self):
        # 历史遗留的备份目录：成功更新后必须被一并清理。
        write_text(self.install / "update" / "backup-stale" / "sentinel.txt", "stale-backup")
        result = self.apply_full_v2()
        self.assertEqual(0, result["exit"], f"完整更新失败：{self.first_line(result)}")
        self.assertTrue(file_exists(result["success_file"]), "缺少成功标记")
        self.assert_file_text("HAA.exe", "v2", "full/HAA.exe")
        self.assert_file_text("HAA.dll", "v2", "full/HAA.dll")
        self.assert_file_text("new-file.txt", "v2", "full/new-file")
        self.assert_file_gone("old-file.txt", "full/旧受管文件")
        self.assert_file_text("MAH-GUI-Preview/config/user.json", CONFIG_KEEP, "full/用户配置保留")
        self.assert_file_text("MAH-GUI-Preview/data/auto_combat/user.json", PRESET_KEEP, "full/未受管预设保留")
        self.assert_file_text(
            "MAH-GUI-Preview/data/auto_combat/default/default.json", "v2", "full/受管内置预设更新"
        )
        self.assert_file_gone("config/update-pending.json", "full/pending 清理")
        self.assert_no_update_dirs("work-*", "完整更新后仍残留 update/work-*")
        self.assert_no_update_dirs("backup-*", "成功更新后仍残留 update/backup-*（含历史遗留）")
        self.assertFalse(file_exists(result["failure_file"]), "成功更新不应写失败标记")

    def test_full_update_allows_managed_dependency_state_directory_names(self):
        managed = [
            "runtime/python/Lib/site-packages/_pytest/config/__init__.py",
            "runtime/python/Lib/site-packages/example/debug/helper.py",
            "runtime/python/Lib/site-packages/example/log/helper.py",
            "runtime/python/Lib/site-packages/example/update/helper.py",
        ]
        old_only = "runtime/python/Lib/site-packages/example/logs/removed.py"
        old_filelist = read_text(self.install / "filelist.txt") or ""
        write_text(self.install / "filelist.txt", old_filelist + "\n".join([*managed, old_only]) + "\n")
        for relative in [*managed, old_only]:
            write_text(self.install / relative, "managed-v1")
        new_filelist = full_filelist(True) + "\n".join(managed) + "\n"
        entries = [
            (name, new_filelist if name == "filelist.txt" else text)
            for name, text in full_entries("v2")
        ] + [(relative, "managed-v2") for relative in managed]
        package = make_package(self.packages / "full-managed-state-names.zip", entries)
        result = self.run_updater(package, "full", "managed-state-names")
        self.assertEqual(0, result["exit"], f"受管依赖目录被误判为用户数据：{self.first_line(result)}")
        for relative in managed:
            self.assert_file_text(relative, "managed-v2", "full/受管依赖文件更新")
        self.assert_file_gone(old_only, "full/受管依赖旧文件删除")

    def test_full_update_handles_260_plus_deep_paths(self):
        install_length = len(str(self.install))
        for deep in (DEEP_MANAGED, DEEP_NEW, DEEP_REMOVED, DEEP_OTA_TARGET):
            self.assertGreater(install_length + 1 + len(deep), 260, f"深路径不够深：{deep}")
        result = self.apply_full_v2()
        self.assertEqual(0, result["exit"], f"完整更新失败：{self.first_line(result)}")
        self.assert_file_text(DEEP_MANAGED, "deep-v2", "deep/修改 260+ 深路径")
        self.assert_file_text(DEEP_NEW, "deep-v2", "deep/新增 260+ 深路径")
        self.assert_file_gone(DEEP_REMOVED, "deep/删除 260+ 深路径")

    def test_full_update_aborts_on_unmanaged_asset_conflict_and_allows_matching_or_managed(self):
        # 1. Seed managed assets/ file (in filelist.txt) + unmanaged user file under assets/ (NOT in filelist.txt)
        write_text(self.install / "assets" / "managed.txt", "managed-v1")
        write_text(self.install / "assets" / "user_custom.txt", "user-owned-v1")
        existing_filelist = (read_text(self.install / "filelist.txt") or "").rstrip("\n")
        write_text(self.install / "filelist.txt", existing_filelist + "\nassets/managed.txt\n")

        # 2. Full package with DIFFERENT content at unmanaged assets/user_custom.txt MUST abort BEFORE mutating any file
        conflict_filelist = full_filelist(True) + "assets/managed.txt\nassets/user_custom.txt\n"
        conflict_entries = [
            (name, conflict_filelist if name == "filelist.txt" else text)
            for name, text in full_entries("v2")
        ] + [
            ("assets/managed.txt", "managed-v2"),
            ("assets/user_custom.txt", "official-conflict-v2"),
        ]
        conflict_pkg = make_package(self.packages / "full-asset-conflict.zip", conflict_entries)
        res_conflict = self.run_updater(conflict_pkg, "full", "full-asset-conflict")
        self.assertEqual(2, res_conflict["exit"], f"未受管 assets 冲突未被拒绝：{self.first_line(res_conflict)}")
        self.assertFalse(file_exists(res_conflict["success_file"]), "冲突拒绝不应写成功标记")
        self.assertTrue(file_exists(res_conflict["failure_file"]), "冲突拒绝缺少失败标记")
        failure_text = read_text(res_conflict["failure_file"]) or ""
        self.assertIn("assets/user_custom.txt", failure_text, f"失败说明缺少冲突路径：{failure_text}")
        self.assertIn("冲突", failure_text, f"失败说明缺少冲突提示：{failure_text}")
        self.assert_file_text("HAA.exe", "v1", "conflict/HAA.exe 不应被修改")
        self.assert_file_text("assets/managed.txt", "managed-v1", "conflict/managed 不应被修改")
        self.assert_file_text("assets/user_custom.txt", "user-owned-v1", "conflict/user_custom 不应被修改")
        self.assert_no_update_dirs("work-*", "conflict/残留 work-*")
        self.assert_no_update_dirs("backup-*", "conflict/残留 backup-*")

        # 3. Full package with MATCHING content at unmanaged assets/user_custom.txt + updated managed file MUST succeed
        match_entries = [
            (name, conflict_filelist if name == "filelist.txt" else text)
            for name, text in full_entries("v2")
        ] + [
            ("assets/managed.txt", "managed-v2"),
            ("assets/user_custom.txt", "user-owned-v1"),
        ]
        match_pkg = make_package(self.packages / "full-asset-match.zip", match_entries)
        res_match = self.run_updater(match_pkg, "full", "full-asset-match")
        self.assertEqual(0, res_match["exit"], f"同内容未受管与受管文件完整升级失败：{self.first_line(res_match)}")
        self.assert_file_text("HAA.exe", "v2", "match/HAA.exe 升级")
        self.assert_file_text("assets/managed.txt", "managed-v2", "match/managed 升级")
        self.assert_file_text("assets/user_custom.txt", "user-owned-v1", "match/user_custom 保持")

        # 4. Legacy install WITHOUT filelist.txt must still upgrade cleanly even if assets/ file differs
        os.unlink(long_path(self.install / "filelist.txt"))
        write_text(self.install / "assets" / "user_custom.txt", "legacy-user-v2")
        legacy_entries = [
            (name, conflict_filelist if name == "filelist.txt" else text)
            for name, text in full_entries("v3")
        ] + [
            ("assets/managed.txt", "managed-v3"),
            ("assets/user_custom.txt", "official-v3"),
        ]
        legacy_pkg = make_package(self.packages / "full-legacy-no-filelist.zip", legacy_entries)
        res_legacy = self.run_updater(legacy_pkg, "full", "full-legacy")
        self.assertEqual(0, res_legacy["exit"], f"无 filelist.txt 的旧安装升级失败：{self.first_line(res_legacy)}")
        self.assert_file_text("HAA.exe", "v3", "legacy/HAA.exe 升级")
        self.assert_file_text("assets/user_custom.txt", "official-v3", "legacy/assets 升级")


class RollbackTests(UpdaterTestCase):
    def test_running_executable_lock_keeps_backup_after_failed_rollback(self):
        with self.locked_running_executable():
            locked_hash = sha256_of(self.install / "HAA.exe")
            package = make_package(
                self.packages / "full-v3.zip",
                full_entries("v3") + [("v3-only.txt", "v3")],
            )
            result = self.run_updater(package, "full", "rollback")
            self.assertNotEqual(0, result["exit"], "被占用的可执行文件被成功替换，文件锁 fixture 无效")
        self.assertTrue(file_exists(result["failure_file"]), "缺少失败标记")
        self.assertFalse(file_exists(result["success_file"]), "失败尝试留下了成功标记")
        failure_text = read_text(result["failure_file"]) or ""
        self.assertIn("回滚失败", failure_text, f"失败标记缺少回滚失败说明：{failure_text}")
        self.assertIn("备份保留在", failure_text, f"失败标记缺少备份保留路径：{failure_text}")
        self.assertEqual(locked_hash, sha256_of(self.install / "HAA.exe"), "被锁可执行文件被改写")
        backups = self.update_subdirectories("backup-*")
        self.assertEqual(1, len(backups), f"回滚失败后应保留 1 个备份，实际 {[b.name for b in backups]}")
        self.assertEqual(
            locked_hash,
            sha256_of(backups[0] / "HAA.exe"),
            "保留的备份没有保存被锁文件的更新前字节",
        )
        self.assert_file_gone("v3-only.txt", "rollback/新文件清理")
        self.assert_no_update_dirs("work-*", "回滚失败后仍残留 update/work-*")

    def test_successful_rollback_removes_this_round_backup(self):
        # 先建立 v2 基线（存在 new-file.txt），再让同名目录顶住包内文件：
        # Apply 在 move 阶段失败，但回滚能正常还原 → 删除本次备份。
        baseline = self.apply_full_v2()
        self.assertEqual(0, baseline["exit"], f"基线完整更新失败：{self.first_line(baseline)}")
        os.makedirs(long_path(self.install / "conflict.txt"), exist_ok=True)
        package = make_package(
            self.packages / "ota-conflict.zip",
            [
                ("new-file.txt", "v2-conflict"),
                ("conflict.txt", "conflict-payload"),
                ("changes.json", '{"deleted":[]}'),
            ],
        )
        result = self.run_updater(package, "ota", "rbsuccess")
        self.assertEqual(2, result["exit"], f"目录冲突未被拒绝：{self.first_line(result)}")
        self.assertTrue(file_exists(result["failure_file"]), "缺少失败标记")
        failure_text = read_text(result["failure_file"]) or ""
        self.assertNotIn("回滚失败", failure_text, f"回滚本应成功却报回滚失败：{failure_text}")
        self.assert_no_update_dirs("backup-*", "回滚成功后本次备份未被删除")
        self.assert_file_text("new-file.txt", "v2", "rbsuccess/已改文件被回滚")
        self.assertTrue(dir_exists(self.install / "conflict.txt"), "rbsuccess/同名目录被破坏")
        self.assert_no_update_dirs("work-*", "回滚成功后仍残留 update/work-*")

    def test_next_success_prunes_backup_kept_from_failed_rollback(self):
        with self.locked_running_executable():
            package = make_package(self.packages / "full-v3.zip", full_entries("v3"))
            result = self.run_updater(package, "full", "rollback")
            self.assertNotEqual(0, result["exit"], "被占用的可执行文件被成功替换")
        self.assertEqual(1, len(self.update_subdirectories("backup-*")), "回滚失败后应保留 1 个备份")
        self.reset_install_baseline()
        result = self.write_ota(
            "ota-prune.zip",
            [("new-file.txt", "v2"), ("changes.json", '{"deleted":[]}')],
            "prune",
        )
        self.assertEqual(0, result["exit"], f"清理轮更新失败：{self.first_line(result)}")
        self.assert_no_update_dirs("backup-*", "成功更新后仍残留上一次保留的 backup-*")


class SecurityTests(UpdaterTestCase):
    def setUp(self) -> None:
        super().setUp()
        result = self.apply_full_v2()
        self.assertEqual(0, result["exit"], f"基线完整更新失败：{self.first_line(result)}")

    def test_unsafe_package_paths_are_rejected(self):
        unsafe_names = [
            "../escape.txt",
            "../../escape.txt",
            "..\\escape.txt",
            "/rooted.txt",
            "C:/drivename.txt",
            "nested/../../escape.txt",
            "nested//empty-segment.txt",
            "nested/./dot-segment.txt",
        ]
        for index, unsafe_name in enumerate(unsafe_names, start=1):
            package = make_package(
                self.packages / f"unsafe-{index}.zip",
                full_entries("v-unsafe", include_deep_new=False) + [(unsafe_name, "bad")],
            )
            result = self.run_updater(package, "full", f"unsafe-{index}")
            self.assertEqual(2, result["exit"], f"不安全路径 {unsafe_name!r} 未被拒绝：{self.first_line(result)}")
            self.assert_file_text("HAA.dll", "v2", f"unsafe/{unsafe_name} 安装未被修改")
        self.assertFalse(file_exists(self.case_dir / "escape.txt"), "逃逸文件被写到安装树之外")

    def test_ota_removelist_escape_is_rejected(self):
        result = self.write_ota(
            "ota-escape.zip",
            [("removelist.txt", "../escape.txt\n"), ("changes.json", '{"deleted":["../escape.txt"]}')],
            "ota-escape",
        )
        self.assertEqual(2, result["exit"], f"OTA 删除清单逃逸未被拒绝：{self.first_line(result)}")
        self.assertFalse(file_exists(self.case_dir / "escape.txt"), "逃逸文件被写到安装树之外")
        self.assert_file_text("HAA.dll", "v2", "ota-escape/安装未被修改")

    def test_protected_user_data_cannot_be_deleted(self):
        cases = [
            ("config", "MAH-GUI-Preview/config/user.json", CONFIG_KEEP),
            ("preset", "MAH-GUI-Preview/data/auto_combat/user.json", PRESET_KEEP),
        ]
        for name, target, expected in cases:
            result = self.write_ota(
                f"ota-delete-{name}.zip",
                [
                    ("changes.json", '{"deleted":["%s"]}' % target),
                    ("removelist.txt", target + "\n"),
                ],
                f"protect-{name}",
            )
            self.assertEqual(2, result["exit"], f"删除受保护 {name} 未被拒绝：{self.first_line(result)}")
            self.assert_file_text(target, expected, f"protected/{name} 未被删除")

    def test_protected_paths_cannot_be_overwritten(self):
        for index, protected in enumerate(
            [
                "config/evil.json",
                "MAH-GUI-Preview/config/evil.json",
                "MAH-GUI-Preview/data/state.json",
                "debug/evil.log",
            ],
            start=1,
        ):
            package = make_package(
                self.packages / f"full-protected-{index}.zip",
                full_entries("v-evil", include_deep_new=False) + [(protected, "evil")],
            )
            result = self.run_updater(package, "full", f"protected-{index}")
            self.assertEqual(2, result["exit"], f"写入受保护路径 {protected} 未被拒绝：{self.first_line(result)}")
            self.assertFalse(file_exists(self.install / protected), f"受保护路径被写入：{protected}")
            self.assert_file_text("HAA.dll", "v2", f"protected/{protected} 安装未被修改")
            self.assert_file_text("MAH-GUI-Preview/config/user.json", CONFIG_KEEP, "protected/用户配置保留")

    def test_mixed_prefix_package_is_rejected(self):
        package = make_package(
            self.packages / "full-mixed-prefix.zip",
            full_entries("v-mixed") + [("HAA/extra.txt", "x")],
        )
        result = self.run_updater(package, "full", "mixed-full")
        self.assertEqual(2, result["exit"], f"混用前缀的完整包未被拒绝：{self.first_line(result)}")
        self.assertIn("不得混用", result["output"], f"拒绝原因不是前缀混用：{result['output']}")

        result = self.write_ota(
            "ota-mixed-prefix.zip",
            [
                ("HAA/prefixed.txt", "prefixed"),
                ("plain.txt", "plain"),
                ("changes.json", '{"deleted":[]}'),
            ],
            "mixed-ota",
        )
        self.assertEqual(2, result["exit"], f"混用前缀的 OTA 包未被拒绝：{self.first_line(result)}")
        self.assertFalse(dir_exists(self.install / "HAA"), "混用前缀包仍然装出了嵌套 HAA 目录")
        self.assert_file_text("HAA.dll", "v2", "mixed/安装未被修改")

    def test_instance_mutex_guard(self):
        package = make_package(self.packages / "full-busy.zip", full_entries("v-busy", include_deep_new=False))
        with self.instance_mutex_held() as fresh:
            self.assertTrue(fresh, "Global\\HAA_INSTANCE_MUTEX 已被其他进程持有，无法验证守卫")
            result = self.run_updater(package, "full", "busy")
        self.assertEqual(2, result["exit"], f"实例互斥未被拒绝：{self.first_line(result)}")
        self.assertIn("另一个 HAA 实例", result["output"], f"拒绝原因不是实例互斥：{result['output']}")
        self.assert_file_text("HAA.dll", "v2", "mutex/安装未被修改")

    def test_reparse_point_inside_install_tree_is_rejected(self):
        target = self.case_dir / "reparse-target"
        os.makedirs(long_path(target), exist_ok=True)
        write_text(target / "target.txt", "target")
        junction = self.install / "reparse-junction"
        created = subprocess.run(
            ["cmd.exe", "/c", "mklink", "/J", str(junction), str(target)],
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
        )
        self.assertEqual(0, created.returncode, f"创建 junction 失败：{created.stdout}{created.stderr}")
        try:
            package = make_package(self.packages / "full-reparse.zip", full_entries("v-reparse", include_deep_new=False))
            result = self.run_updater(package, "full", "reparse")
            self.assertEqual(2, result["exit"], f"安装树中的重解析点未被拒绝：{self.first_line(result)}")
            self.assertIn("重解析点", result["output"], f"拒绝原因不是重解析点：{result['output']}")
            self.assert_file_text("HAA.dll", "v2", "reparse/安装未被修改")
        finally:
            os.rmdir(long_path(junction))
        self.assertTrue(dir_exists(target), "junction 目标目录被误删")


class OtaAndLayoutTests(UpdaterTestCase):
    def setUp(self) -> None:
        super().setUp()
        result = self.apply_full_v2()
        self.assertEqual(0, result["exit"], f"基线完整更新失败：{self.first_line(result)}")

    def test_ota_updates_deep_paths_and_cleans_managed_download(self):
        managed_dir = self.install / "update" / "packages"
        os.makedirs(long_path(managed_dir), exist_ok=True)
        package = make_package(
            managed_dir / "ota-v2.1.zip",
            [
                ("new-file.txt", "v2.1"),
                (DEEP_MANAGED, "deep-v2.1"),
                (DEEP_OTA_TARGET, "deep-ota-new"),
                ("changes.json", '{"deleted":["%s"]}' % DEEP_NEW),
                ("removelist.txt", DEEP_NEW + "\n"),
            ],
        )
        relaunch = self.case_dir / "relaunch-stub.exe"
        shutil.copy2(SYSTEM_ROOT / "System32" / "whoami.exe", relaunch)
        result = self.run_updater(package, "ota", "ota", relaunch=relaunch)
        self.assertEqual(0, result["exit"], f"OTA 更新失败：{self.first_line(result)}")
        self.assertTrue(file_exists(result["success_file"]), "缺少 OTA 成功标记")
        self.assertNotIn("重启 HAA 失败", result["output"], "重启宿主失败")
        self.assert_file_text("new-file.txt", "v2.1", "ota/new-file")
        self.assert_file_text("MAH-GUI-Preview/config/user.json", CONFIG_KEEP, "ota/用户配置保留")
        self.assert_file_text("MAH-GUI-Preview/data/auto_combat/user.json", PRESET_KEEP, "ota/未受管预设保留")
        self.assertFalse(file_exists(package), "已安装的 OTA 包未被从 update/packages 清理")
        self.assert_no_update_dirs("work-*", "OTA 后仍残留 update/work-*")
        self.assert_no_update_dirs("backup-*", "OTA 成功后仍残留 update/backup-*")
        # 同一轮证明 260+ 深路径的新增/修改/删除全部由 .NET 更新器完成（测试未做任何解压）。
        self.assert_file_text(DEEP_MANAGED, "deep-v2.1", "deep/修改 260+ 深路径")
        self.assert_file_gone(DEEP_NEW, "deep/删除 260+ 深路径")
        self.assert_file_text(DEEP_OTA_TARGET, "deep-ota-new", "deep/新增 260+ 深路径")
        self.assertGreater(len(str(self.install)) + 1 + len(DEEP_OTA_TARGET), 260, "OTA 深路径不够深")

    def test_prefixed_full_package_strips_haa_prefix(self):
        package = make_package(self.packages / "full-v2p-prefixed.zip", full_entries("v2p"), prefix="HAA/")
        write_text(self.install / "update" / "runner-orphan" / "sentinel.txt", "orphan")
        result = self.run_updater(package, "full", "prefixed")
        self.assertEqual(0, result["exit"], f"带 HAA/ 前缀的完整包失败：{self.first_line(result)}")
        self.assert_file_text("HAA.exe", "v2p", "prefixed/HAA.exe")
        self.assert_file_text("HAA.dll", "v2p", "prefixed/HAA.dll")
        self.assert_file_text("new-file.txt", "v2p", "prefixed/new-file")
        self.assert_file_text("MAH-GUI-Preview/config/user.json", CONFIG_KEEP, "prefixed/用户配置保留")
        self.assert_file_text(DEEP_MANAGED, "deep-v2p", "prefixed/深路径更新")
        # 从安装树外运行时，接管互斥量后应清理全部 update/runner-*（当前没有"当前 runner"）。
        self.assert_no_update_dirs("runner-*", "从安装树外运行时未清理 update/runner-*")

    def test_prefixed_package_with_root_directory_entry_is_accepted(self):
        # 7-Zip / Compress-Archive / Explorer 生成的 ZIP 会写入顶层目录条目 `HAA/`。
        entries = [("HAA/", "")]
        entries.extend(("HAA/" + name, text) for name, text in full_entries("v-dir"))
        package = make_package(self.packages / "full-prefixed-direntry.zip", entries)
        result = self.run_updater(package, "full", "direntry")
        self.assertEqual(0, result["exit"], f"带顶层目录条目的前缀包被拒绝：{self.first_line(result)}")
        self.assert_file_text("HAA.exe", "v-dir", "direntry/HAA.exe")
        self.assert_file_text(DEEP_MANAGED, "deep-v-dir", "direntry/深路径更新")
        self.assertFalse(dir_exists(self.install / "HAA"), "前缀包被装成了嵌套 HAA 目录")

    def test_staged_runner_topology_cleans_stale_runners(self):
        for stale in ("runner-stale-a", "runner-stale-b"):
            write_text(self.install / "update" / stale / "sentinel.txt", "stale")
        runner_dir = self.install / "update" / ("runner-" + uuid.uuid4().hex)
        os.makedirs(long_path(runner_dir), exist_ok=True)
        for name in ("HAA.Updater.exe", "HAA.Updater.dll", "HAA.Updater.deps.json", "HAA.Updater.runtimeconfig.json"):
            shutil.copy2(UPDATER_OUTPUT_DIR / name, long_path(runner_dir / name))
        runner_dll = runner_dir / "HAA.Updater.dll"
        runner_hash = sha256_of(runner_dll)
        deps_hash = sha256_of(runner_dir / "HAA.Updater.deps.json")
        package = make_package(
            self.packages / "full-v3s.zip",
            full_entries("v3s")
            + [("updater/HAA.Updater.exe", "v3s-updater"), ("updater/HAA.Updater.dll", "v3s-updater")],
        )
        result = self.run_updater(package, "full", "staged", updater=runner_dll, cwd=runner_dir)
        self.assertEqual(0, result["exit"], f"从 update/runner-* 运行的更新失败：{self.first_line(result)}")
        self.assert_file_text("HAA.exe", "v3s", "staged/HAA.exe")
        self.assert_file_text("updater/HAA.Updater.exe", "v3s-updater", "staged/updater 载荷更新")
        self.assert_file_text("updater/HAA.Updater.dll", "v3s-updater", "staged/updater dll 更新")
        self.assertEqual(runner_hash, sha256_of(runner_dll), "正在运行的更新器程序集被覆盖")
        self.assertEqual(deps_hash, sha256_of(runner_dir / "HAA.Updater.deps.json"), "当前 runner 内容被改动")
        self.assertTrue(dir_exists(runner_dir), "当前 runner 目录被删除")
        remaining = self.update_subdirectories("runner-*")
        self.assertEqual(
            [str(runner_dir)],
            [str(path) for path in remaining],
            f"应只剩当前 runner，实际 {[p.name for p in remaining]}",
        )
        self.assert_file_text("MAH-GUI-Preview/config/user.json", CONFIG_KEEP, "staged/用户配置保留")
        self.assert_file_text("MAH-GUI-Preview/data/auto_combat/user.json", PRESET_KEEP, "staged/未受管预设保留")


class ResultMarkerTests(UpdaterTestCase):
    def test_stale_success_marker_is_cleared_before_update(self):
        stale = self.install / "update" / "retry-success.txt"
        write_text(stale, "stale-success-marker")
        # 该包会被拒绝（写入受保护目录），因此只应留下失败标记，不得留下成功标记。
        package = make_package(
            self.packages / "full-evil.zip",
            full_entries("v-evil", include_deep_new=False) + [("config/evil.json", "evil")],
        )
        result = self.run_updater(package, "full", "retry")
        self.assertEqual(2, result["exit"], f"受保护路径未被拒绝：{self.first_line(result)}")
        self.assertFalse(file_exists(stale), "上次尝试遗留的成功标记未被清除")
        self.assertTrue(file_exists(result["failure_file"]), "缺少失败标记")
        self.assert_file_text("HAA.exe", "v1", "retry/安装未被修改")

    def test_success_marker_is_written_after_pending_commit(self):
        result = self.apply_full_v2()
        self.assertEqual(0, result["exit"], f"完整更新失败：{self.first_line(result)}")
        self.assertTrue(file_exists(result["success_file"]), "缺少成功标记")
        self.assert_file_gone("config/update-pending.json", "成功更新后 pending 未清理")
        self.assertIn("已安装 FULL 更新包", read_text(result["success_file"]) or "")


class UpdaterBuildTests(unittest.TestCase):
    """构建前置检查：确认被测二进制与当前源码同源（不构建、不改源码）。"""

    def test_updater_binary_is_newer_than_source(self):
        source = REPO_ROOT / "src" / "Haa.Updater" / "Program.cs"
        self.assertTrue(UPDATER_DLL.is_file(), f"更新器未构建：{UPDATER_DLL}")
        self.assertTrue(source.is_file(), f"找不到源码：{source}")
        self.assertGreaterEqual(
            UPDATER_DLL.stat().st_mtime,
            source.stat().st_mtime,
            "HAA.Updater.dll 早于 Program.cs，请先 dotnet build -c Release",
        )


GENERIC_READ = 0x80000000
FILE_SHARE_READ = 0x00000001
OPEN_EXISTING = 3
FILE_ATTRIBUTE_NORMAL = 0x00000080
INVALID_HANDLE_VALUE = wintypes.HANDLE(-1).value

KERNEL32.CreateFileW.argtypes = [
    wintypes.LPCWSTR,
    wintypes.DWORD,
    wintypes.DWORD,
    wintypes.LPVOID,
    wintypes.DWORD,
    wintypes.DWORD,
    wintypes.HANDLE,
]
KERNEL32.CreateFileW.restype = wintypes.HANDLE


class ResourceUpdateTests(UpdaterTestCase):
    """Module 2.1: 事务性 resource 更新（能力声明、仅作用于 assets/、越界拒绝、中段锁文件全量回滚）。"""

    def snapshot_tree(self, root_dir: Path) -> dict[str, str]:
        snap: dict[str, str] = {}
        if not dir_exists(root_dir):
            return snap
        for dirpath, _dirnames, filenames in os.walk(long_path(root_dir)):
            for fname in sorted(filenames):
                full = Path(dirpath) / fname
                rel = os.path.relpath(str(full), long_path(root_dir)).replace("\\", "/")
                snap[rel] = sha256_of(full)
        return snap

    @contextlib.contextmanager
    def lock_file_read_shared_no_write_delete(self, path: Path):
        """以 FILE_SHARE_READ 打开句柄（允许备份读取，但禁止覆盖/重命名/删除）。"""
        handle = KERNEL32.CreateFileW(
            long_path(path),
            GENERIC_READ,
            FILE_SHARE_READ,
            None,
            OPEN_EXISTING,
            FILE_ATTRIBUTE_NORMAL,
            None,
        )
        self.assertNotEqual(
            INVALID_HANDLE_VALUE,
            handle,
            f"CreateFileW 锁文件失败：{path} ({ctypes.WinError(ctypes.get_last_error())})",
        )
        try:
            yield handle
        finally:
            KERNEL32.CloseHandle(handle)

    def valid_interface_json(self, version: str, resource_paths: list[str] | None = None) -> str:
        import json

        paths = resource_paths if resource_paths is not None else ["resource/base"]
        return json.dumps(
            {
                "interface_version": 2,
                "name": "HAA",
                "version": version,
                "resource": [{"name": "Official_CN", "path": paths}],
                "task": [{"name": "启动游戏", "entry": "Startup.Entry", "default_check": True}],
            },
            ensure_ascii=False,
        )

    def seed_assets_and_protected_data(self) -> None:
        write_text(self.install / "assets" / "interface.json", self.valid_interface_json("v1.0.0"))
        write_text(self.install / "assets" / "resource" / "base" / "pipeline.json", '{"Startup.Entry":{"next":[]}}')
        write_text(self.install / "assets" / "01_first.json", "first-v1-content")
        write_text(self.install / "assets" / "02_second.json", "second-v1-content")
        write_text(self.install / "assets" / "retired.txt", "retired-managed-v1")
        write_text(self.install / "assets" / "user_custom.txt", "untracked-user-owned-asset")
        existing_filelist = (read_text(self.install / "filelist.txt") or "").rstrip("\n")
        managed_assets = [
            "assets/01_first.json",
            "assets/02_second.json",
            "assets/interface.json",
            "assets/resource/base/pipeline.json",
            "assets/retired.txt",
        ]
        write_text(self.install / "filelist.txt", existing_filelist + "\n" + "\n".join(managed_assets) + "\n")
        write_text(self.install / "config" / "haa.json", '{"theme":"Dark","keep":true}')
        write_text(self.install / "data" / "state.json", '{"weekly":"done"}')
        write_text(self.install / "data" / "auto_combat" / "user_team.json", '{"team":"custom"}')

    def test_capabilities_flag_advertises_transactional_resource(self):
        import json

        completed = subprocess.run(
            [str(DOTNET), str(UPDATER_DLL), "--capabilities"],
            cwd=str(REPO_ROOT),
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=30,
        )
        self.assertEqual(0, completed.returncode, f"--capabilities 返回非零：{completed.stderr}")
        payload = json.loads(completed.stdout.strip())
        self.assertIn("resource", payload.get("packageTypes", []))
        self.assertTrue(payload.get("transactionalResource"), f"缺少 transactionalResource=true: {payload}")

    def test_resource_update_happy_path_manages_filelist_preserves_user_files_and_retains_rollback(self):
        import json

        self.seed_assets_and_protected_data()
        config_before = self.snapshot_tree(self.install / "config")
        data_before = self.snapshot_tree(self.install / "data")
        filelist_before_text = read_text(self.install / "filelist.txt") or ""
        non_asset_lines_before = [
            line for line in filelist_before_text.splitlines() if not line.strip().lower().startswith("assets/")
        ]
        exe_hash_before = sha256_of(self.install / "HAA.exe")

        package = make_package(
            self.packages / "resource-v1.0.2.zip",
            [
                ("assets/interface.json", self.valid_interface_json("v1.0.2")),
                ("assets/01_first.json", "first-v2-content"),
                ("assets/02_second.json", "second-v2-content"),
                ("assets/new.txt", "brand-new-managed-asset"),
                ("assets/resource/base/pipeline.json", '{"Startup.Entry":{"next":["Done"]}}'),
                ("assets/data/task_capabilities.json", '{"schemaVersion":1,"tasks":{"Startup.Entry":{"isStartupPanel":true}}}'),
            ],
        )
        result = self.run_updater(package, "resource", "res-happy")
        self.assertEqual(0, result["exit"], f"资源更新失败：{self.first_line(result)}")
        self.assertTrue(file_exists(result["success_file"]), "缺少资源更新成功标记")
        self.assertFalse(file_exists(result["failure_file"]), "成功资源更新不应留下失败标记")
        self.assertIn("已安装 RESOURCE 更新包", read_text(result["success_file"]) or "")
        self.assert_file_gone("config/update-pending.json", "resource/pending 清理")
        self.assert_no_update_dirs("work-*", "resource 成功后残留 work-*")
        self.assert_no_update_dirs("backup-*", "resource 成功后残留 backup-*")

        # Managed assets updated / added / retired cleanly; untracked user asset preserved untouched
        self.assert_file_text("assets/interface.json", self.valid_interface_json("v1.0.2"), "resource/interface")
        self.assert_file_text("assets/01_first.json", "first-v2-content", "resource/01_first")
        self.assert_file_text("assets/new.txt", "brand-new-managed-asset", "resource/new")
        self.assert_file_gone("assets/retired.txt", "resource/retired managed file should be deleted")
        self.assert_file_text("assets/user_custom.txt", "untracked-user-owned-asset", "resource/untracked user asset preserved")

        # filelist.txt preserves non-assets/ lines verbatim and updates assets/ entries cleanly
        filelist_after = (read_text(self.install / "filelist.txt") or "").splitlines()
        self.assertEqual(
            non_asset_lines_before,
            [line for line in filelist_after if not line.strip().lower().startswith("assets/")],
            "filelist.txt 非 assets/ 行未被原样保留",
        )
        asset_lines_after = [line for line in filelist_after if line.strip().lower().startswith("assets/")]
        self.assertNotIn("assets/retired.txt", asset_lines_after)
        self.assertIn("assets/new.txt", asset_lines_after)
        self.assertIn("assets/interface.json", asset_lines_after)
        self.assertNotIn("assets/user_custom.txt", asset_lines_after)

        # Unconfirmed rollback backup & marker MUST be retained after exit 0 until first-boot confirmation
        unconfirmed_path = self.install / "config" / "resource-update-unconfirmed.json"
        self.assertTrue(file_exists(unconfirmed_path), "缺少首次启动确认标记 config/resource-update-unconfirmed.json")
        unconfirmed = json.loads(read_text(unconfirmed_path) or "{}")
        self.assertIs(False, unconfirmed.get("inProgress"), f"成功完成后 inProgress 必须为 false：{unconfirmed}")
        self.assertEqual("v1.0.2", unconfirmed.get("targetVersion"))
        self.assertEqual("v1.0.0", unconfirmed.get("previousVersion"))
        self.assertTrue(unconfirmed.get("hadFilelist"))
        self.assertIn("assets/new.txt", unconfirmed.get("createdPaths", []))
        self.assertIn("assets/retired.txt", unconfirmed.get("deletedPaths", []))

        rollback_dirs = self.update_subdirectories("resource-rollback-*")
        self.assertEqual(1, len(rollback_dirs), f"应保留 1 个首次启动回滚备份，实际 {[d.name for d in rollback_dirs]}")
        self.assertEqual(str(rollback_dirs[0]), unconfirmed.get("backupDir"))
        self.assertEqual(filelist_before_text, read_text(rollback_dirs[0] / "filelist.txt"), "回滚备份缺少原始 filelist.txt")
        self.assertEqual("retired-managed-v1", read_text(rollback_dirs[0] / "assets" / "retired.txt"), "回滚备份缺少已移除受管文件")
        self.assertIn("v1.0.0", read_text(rollback_dirs[0] / "assets" / "interface.json") or "")

        # config/ (ignoring cleared update-pending.json and new unconfirmed marker), data/, and HAA.exe untouched
        config_before.pop("update-pending.json", None)
        config_after = self.snapshot_tree(self.install / "config")
        config_after.pop("resource-update-unconfirmed.json", None)
        self.assertEqual(config_before, config_after, "config/ 被意外修改")
        self.assertEqual(data_before, self.snapshot_tree(self.install / "data"), "data/ 被意外修改")
        self.assertEqual(exe_hash_before, sha256_of(self.install / "HAA.exe"), "HAA.exe 被意外修改")

        # Uniform HAA/assets/ prefix is also supported cleanly and prunes older rollback snapshot
        prefixed_pkg = make_package(
            self.packages / "resource-prefixed-v1.0.3.zip",
            [
                ("HAA/assets/interface.json", self.valid_interface_json("v1.0.3")),
                ("HAA/assets/resource/base/pipeline.json", '{"Startup.Entry":{"next":["Prefixed"]}}'),
            ],
        )
        result2 = self.run_updater(prefixed_pkg, "resource", "res-prefixed")
        self.assertEqual(0, result2["exit"], f"带 HAA/ 前缀资源包失败：{self.first_line(result2)}")
        self.assert_file_text("assets/interface.json", self.valid_interface_json("v1.0.3"), "resource/prefixed")
        self.assertFalse(dir_exists(self.install / "HAA"), "前缀资源包生成了嵌套 HAA 目录")
        self.assertEqual(1, len(self.update_subdirectories("resource-rollback-*")), "旧回滚备份应被新回滚备份替换")

    def test_resource_update_rejects_unparseable_interface_and_bad_schema_before_mutating(self):
        import json

        self.seed_assets_and_protected_data()
        assets_before = self.snapshot_tree(self.install / "assets")
        filelist_before = sha256_of(self.install / "filelist.txt")
        config_before = self.snapshot_tree(self.install / "config")
        config_before.pop("update-pending.json", None)
        data_before = self.snapshot_tree(self.install / "data")

        invalid_payloads = [
            ("name-only", [("assets/interface.json", json.dumps({
                "version": "v1.0.2", "task": [{"name": "start"}],
                "resource": [{"path": ["resource/base"]}]})),
                ("assets/resource/base/pipeline.json", '{"Startup.Entry":{}}')]),
            ("no-pipeline", [("assets/interface.json", self.valid_interface_json("v1.0.2")),
                             ("assets/resource/base/new.txt", "text only")]),
            ("wrong-node", [("assets/interface.json", self.valid_interface_json("v1.0.2")),
                            ("assets/resource/base/pipeline.json", '{"NotStartup":{}}')]),
            ("unmanaged-collision", [("assets/interface.json", self.valid_interface_json("v1.0.2")),
                                       ("assets/resource/base/pipeline.json", '{"Startup.Entry":{}}'),
                                       ("assets/user_custom.txt", "official")]),
            ("broken-json-brace", [("assets/interface.json", "{"), ("assets/resource/base/pipeline.json", "{}")]),
            ("empty-object", [("assets/interface.json", "{}"), ("assets/resource/base/pipeline.json", "{}")]),
            ("missing-interface", [("assets/resource/base/pipeline.json", "{}")]),
            (
                "missing-tasks",
                [
                    ("assets/interface.json", '{"version":"v1.0.2","task":[],"resource":[{"name":"CN","path":["resource/base"]}]}'),
                    ("assets/resource/base/pipeline.json", "{}"),
                ],
            ),
            (
                "missing-resource-path",
                [
                    ("assets/interface.json", self.valid_interface_json("v1.0.2", ["resource/nonexistent"])),
                    ("assets/resource/base/pipeline.json", "{}"),
                ],
            ),
            (
                "broken-task-capabilities",
                [
                    ("assets/interface.json", self.valid_interface_json("v1.0.2")),
                    ("assets/resource/base/pipeline.json", "{}"),
                    ("assets/data/task_capabilities.json", "{"),
                ],
            ),
        ]

        for label, entries in invalid_payloads:
            pkg = make_package(self.packages / f"res-bad-{label}.zip", entries)
            res = self.run_updater(pkg, "resource", f"res-bad-{label}")
            self.assertEqual(2, res["exit"], f"非法资源包 {label} 未被拒绝：{self.first_line(res)}")
            self.assertFalse(file_exists(res["success_file"]), f"{label} 不应写成功标记")
            self.assertEqual(assets_before, self.snapshot_tree(self.install / "assets"), f"{label} 修改了 assets/")
            self.assertEqual(filelist_before, sha256_of(self.install / "filelist.txt"), f"{label} 修改了 filelist.txt")
            self.assertEqual(config_before, self.snapshot_tree(self.install / "config"), f"{label} 修改了 config/")
            self.assertEqual(data_before, self.snapshot_tree(self.install / "data"), f"{label} 修改了 data/")
            self.assert_no_update_dirs("work-*", f"{label} 残留 work-*")
            self.assert_no_update_dirs("backup-*", f"{label} 残留 backup-*")
            self.assert_no_update_dirs("resource-rollback-*", f"{label} 残留 resource-rollback-*")
            self.assert_file_gone("config/resource-update-unconfirmed.json", f"{label} 不应写未确认标记")

        # Pending targetVersion mismatch must also be rejected before any mutation
        mismatch_pkg = make_package(
            self.packages / "res-version-mismatch.zip",
            [
                ("assets/interface.json", self.valid_interface_json("v1.0.2")),
                ("assets/resource/base/pipeline.json", "{}"),
            ],
        )
        write_text(
            self.install / "config" / "update-pending.json",
            json.dumps({"targetVersion": "v1.0.9", "packagePath": str(mismatch_pkg), "packageType": "resource"}),
        )
        res_mismatch = self.run_updater(mismatch_pkg, "resource", "res-ver-mismatch")
        self.assertEqual(2, res_mismatch["exit"], f"版本不匹配未被拒绝：{self.first_line(res_mismatch)}")
        self.assertEqual(assets_before, self.snapshot_tree(self.install / "assets"), "版本不匹配修改了 assets/")
        self.assertEqual(filelist_before, sha256_of(self.install / "filelist.txt"), "版本不匹配修改了 filelist.txt")
        self.assert_no_update_dirs("resource-rollback-*", "版本不匹配残留 resource-rollback-*")

    def test_resource_update_rejects_outside_assets_and_traversal_before_mutating(self):
        self.seed_assets_and_protected_data()
        assets_before = self.snapshot_tree(self.install / "assets")
        filelist_before = sha256_of(self.install / "filelist.txt")
        config_before = self.snapshot_tree(self.install / "config")
        config_before.pop("update-pending.json", None)
        data_before = self.snapshot_tree(self.install / "data")

        invalid_cases = [
            ("outside-config", [("assets/01_first.json", "should-not-apply"), ("config/haa.json", "evil")]),
            ("outside-data", [("assets/01_first.json", "should-not-apply"), ("data/state.json", "evil")]),
            ("outside-root-exe", [("assets/01_first.json", "should-not-apply"), ("HAA.exe", "evil")]),
            ("traversal-assets", [("assets/01_first.json", "should-not-apply"), ("assets/../config/haa.json", "evil")]),
            ("traversal-escape", [("assets/01_first.json", "should-not-apply"), ("../escape.txt", "evil")]),
            ("empty-zip", []),
        ]

        for label, entries in invalid_cases:
            package = make_package(self.packages / f"res-invalid-{label}.zip", entries)
            result = self.run_updater(package, "resource", f"res-inv-{label}")
            self.assertEqual(2, result["exit"], f"非法资源包 {label} 未被拒绝：{self.first_line(result)}")
            self.assertEqual(assets_before, self.snapshot_tree(self.install / "assets"), f"{label} 修改了 assets/")
            self.assertEqual(filelist_before, sha256_of(self.install / "filelist.txt"), f"{label} 修改了 filelist.txt")
            self.assertEqual(config_before, self.snapshot_tree(self.install / "config"), f"{label} 修改了 config/")
            self.assertEqual(data_before, self.snapshot_tree(self.install / "data"), f"{label} 修改了 data/")
        self.assertFalse(file_exists(self.case_dir / "escape.txt"), "逃逸文件被写到安装树之外")

    def test_resource_update_fault_injection_lock_second_file_rolls_back_entire_batch(self):
        """锁住 assets/ 中的第 2 个文件：第 1 个已替换文件、新建子目录、受管移除项与 filelist.txt 必须整批字节级回滚。"""
        self.seed_assets_and_protected_data()
        assets_before = self.snapshot_tree(self.install / "assets")
        filelist_before = sha256_of(self.install / "filelist.txt")
        config_before = self.snapshot_tree(self.install / "config")
        config_before.pop("update-pending.json", None)
        data_before = self.snapshot_tree(self.install / "data")

        package = make_package(
            self.packages / "resource-fault-v2.zip",
            [
                ("assets/00_created_dir/new_first.json", "created-before-failure"),
                ("assets/01_first.json", "first-v2-mutated-before-failure"),
                ("assets/02_second.json", "second-v2-blocked-by-lock"),
                ("assets/interface.json", self.valid_interface_json("v1.0.2")),
                ("assets/resource/base/pipeline.json", '{"Startup.Entry":{"next":[]}}'),
            ],
        )

        with self.lock_file_read_shared_no_write_delete(self.install / "assets" / "02_second.json"):
            result = self.run_updater(package, "resource", "res-fault")

        self.assertNotEqual(0, result["exit"], "第 2 个文件被锁时资源更新居然返回 0")
        self.assertEqual(2, result["exit"], f"预期退出码 2，实际 {result['exit']}")
        self.assertTrue(file_exists(result["failure_file"]), "缺少失败标记")
        self.assertFalse(file_exists(result["success_file"]), "失败的资源更新不应写成功标记")
        failure_text = read_text(result["failure_file"]) or ""
        self.assertNotIn("回滚失败", failure_text, f"事务回滚本应完全成功，却报回滚失败：{failure_text}")
        self.assert_no_update_dirs("work-*", "回滚后仍残留 update/work-*")
        self.assert_no_update_dirs("backup-*", "回滚成功后仍残留 update/backup-*")
        self.assert_no_update_dirs("resource-rollback-*", "回滚成功后仍残留 update/resource-rollback-*")
        self.assert_file_gone("config/resource-update-unconfirmed.json", "回滚后不应留下未确认标记")
        self.assertFalse(dir_exists(self.install / "assets" / "00_created_dir"), "新建子目录未被回滚删除")

        # Byte-for-byte SHA-256 identity across entire assets/, filelist.txt, config/, and data/ trees
        self.assertEqual(assets_before, self.snapshot_tree(self.install / "assets"), "assets/ 未字节级完整回滚")
        self.assertEqual(filelist_before, sha256_of(self.install / "filelist.txt"), "filelist.txt 未字节级完整回滚")
        self.assertEqual(config_before, self.snapshot_tree(self.install / "config"), "config/ 被意外修改")
        self.assertEqual(data_before, self.snapshot_tree(self.install / "data"), "data/ 被意外修改")

    def test_resource_update_fault_injection_lock_retired_file_rolls_back_deleted_replaced_and_filelist(self):
        """锁住第 2 个待删除的受管文件：前面已替换/新建/已删除的受管文件与 filelist.txt 全部字节级回滚。"""
        self.seed_assets_and_protected_data()
        write_text(self.install / "assets" / "retired_z_locked.txt", "locked-retired-v1")
        fl = read_text(self.install / "filelist.txt") or ""
        write_text(self.install / "filelist.txt", fl + "assets/retired_z_locked.txt\n")

        assets_before = self.snapshot_tree(self.install / "assets")
        filelist_before = sha256_of(self.install / "filelist.txt")

        package = make_package(
            self.packages / "resource-fault-retire.zip",
            [
                ("assets/01_first.json", "first-v2"),
                ("assets/02_second.json", "second-v2"),
                ("assets/new_created.txt", "new-v2"),
                ("assets/interface.json", self.valid_interface_json("v1.0.2")),
                ("assets/resource/base/pipeline.json", '{"Startup.Entry":{"next":[]}}'),
            ],
        )

        with self.lock_file_read_shared_no_write_delete(self.install / "assets" / "retired_z_locked.txt"):
            result = self.run_updater(package, "resource", "res-fault-retire")

        self.assertEqual(2, result["exit"], f"预期退出码 2，实际 {result['exit']}")
        self.assertEqual(assets_before, self.snapshot_tree(self.install / "assets"), "已删除受管文件/已替换文件未完整回滚")
        self.assertEqual(filelist_before, sha256_of(self.install / "filelist.txt"), "filelist.txt 未完整回滚")
        self.assert_no_update_dirs("resource-rollback-*", "回滚成功后不应残留 resource-rollback-*")
        self.assert_file_gone("config/resource-update-unconfirmed.json", "回滚后不应残留未确认标记")

    def test_resource_update_writes_in_progress_marker_before_mutating_and_rollback_restores_interrupted_state(self):
        """证明 inProgress=true 标记先于任何 assets/filelist 写入落盘，且中断态可从该标记与备份字节级恢复。"""
        import json

        self.seed_assets_and_protected_data()
        assets_before = self.snapshot_tree(self.install / "assets")
        filelist_before = sha256_of(self.install / "filelist.txt")

        package = make_package(
            self.packages / "resource-crashsafe-v1.0.2.zip",
            [
                ("assets/interface.json", self.valid_interface_json("v1.0.2")),
                ("assets/01_first.json", "first-v2-content"),
                ("assets/02_second.json", "second-v2-content"),
                ("assets/new_sub/added.txt", "added-v2"),
                ("assets/resource/base/pipeline.json", '{"Startup.Entry":{"next":["Done"]}}'),
            ],
        )

        # 1. Prove write ordering: block config/resource-update-unconfirmed.json with a directory.
        #    Because inProgress=true MUST be written BEFORE mutating assets/ or filelist.txt,
        #    the updater must fail with zero mutations to assets/ and filelist.txt!
        marker_path = self.install / "config" / "resource-update-unconfirmed.json"
        os.makedirs(long_path(marker_path), exist_ok=True)
        blocked = self.run_updater(package, "resource", "res-marker-order")
        self.assertEqual(2, blocked["exit"], f"阻塞 marker 写入时应失败：{self.first_line(blocked)}")
        self.assertEqual(assets_before, self.snapshot_tree(self.install / "assets"), "marker 写失败前不应修改 assets/")
        self.assertEqual(filelist_before, sha256_of(self.install / "filelist.txt"), "marker 写失败前不应修改 filelist.txt")
        self.assert_no_update_dirs("resource-rollback-*", "marker 写失败后应清理备份目录")
        os.rmdir(long_path(marker_path))

        # 2. Run clean apply -> verify inProgress=false, then simulate a hard-kill mid-apply state
        #    (inProgress=true + partially mutated assets/ & filelist.txt) and verify backup+marker
        #    restores assets/ and filelist.txt byte-for-byte.
        ok = self.run_updater(package, "resource", "res-crashsafe-ok")
        self.assertEqual(0, ok["exit"], f"正常资源更新失败：{self.first_line(ok)}")
        marker = json.loads(read_text(marker_path) or "{}")
        self.assertIs(False, marker.get("inProgress"))
        self.assertIn("assets/new_sub/added.txt", marker.get("createdPaths", []))
        self.assertIn("assets/new_sub", marker.get("createdDirs", []))
        self.assertIn("assets/retired.txt", marker.get("deletedPaths", []))
        backup_dir = Path(marker["backupDir"])
        self.assertTrue(dir_exists(backup_dir))

        # Simulate interrupted mid-apply state on disk (partial writes + inProgress=true)
        marker["inProgress"] = True
        write_text(marker_path, json.dumps(marker, ensure_ascii=False, indent=2))
        write_text(self.install / "assets" / "01_first.json", "corrupted-half-written-v2")
        write_text(self.install / "filelist.txt", "HAA.exe\nassets/partial-corrupt.txt\n")

        # Replay exact rollback contract from marker + backupDir
        for rel in reversed(marker.get("createdPaths", [])):
            target = self.install / rel
            if file_exists(target):
                os.unlink(long_path(target))
        backup_assets = backup_dir / "assets"
        for dirpath, _dirnames, filenames in os.walk(long_path(backup_assets)):
            for fname in filenames:
                src = Path(dirpath) / fname
                rel = os.path.relpath(str(src), long_path(backup_assets))
                dst = self.install / "assets" / rel
                os.makedirs(long_path(dst.parent), exist_ok=True)
                shutil.copy2(long_path(src), long_path(dst))
        if marker.get("hadFilelist"):
            shutil.copy2(long_path(backup_dir / "filelist.txt"), long_path(self.install / "filelist.txt"))
        for d in sorted(marker.get("createdDirs", []), key=len, reverse=True):
            full_d = self.install / d
            if dir_exists(full_d) and not os.listdir(long_path(full_d)):
                os.rmdir(long_path(full_d))

        self.assertEqual(assets_before, self.snapshot_tree(self.install / "assets"), "中断回滚后 assets/ 未字节级还原")
        self.assertEqual(filelist_before, sha256_of(self.install / "filelist.txt"), "中断回滚后 filelist.txt 未字节级还原")


if __name__ == "__main__":
    unittest.main(verbosity=2)

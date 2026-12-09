"""Pure Python 3.12 stdlib build, test, and lean portable packaging tool for HAA.

Assembles dist/HAA with:
- Self-contained win-x64 WPF host (HAA.exe, PublishReadyToRun=true, 4 satellite languages, zero WinRT SDK)
- Single-file HAA.Updater.exe (NativeAOT when MSVC linker available, else trimmed compressed single-file)
- Single shared copy of required MaaFramework native DLLs in root (zero duplicate 87 MB copy in Python)
- Lean Embeddable CPython 3.12 runtime (python312.zip + python312._pth + only maa/numpy/hanzidentifier/zhon + .pyc)
- Exact 4 OCR models synced into assets/resource/*/model/ocr (never shipping 262 MB MaaCommonAssets)
"""

from __future__ import annotations

import argparse
import compileall
import hashlib
import json
import os
from pathlib import Path
import py_compile
import shutil
import subprocess
import sys
import zipfile

REPO_ROOT = Path(__file__).resolve().parents[1]
DOTNET_EXE = REPO_ROOT / ".tools" / "dotnet" / "dotnet.exe"
NUGET_CACHE = REPO_ROOT / ".tools" / "nuget"
DOTNET_HOME = REPO_ROOT / ".tools" / "dotnet-home"
VENV_PYTHON = REPO_ROOT / ".venv" / "Scripts" / "python.exe"
VENV_SITE = REPO_ROOT / ".venv" / "Lib" / "site-packages"

# Native MaaFramework DLLs in maa/bin that HAA (Android ADB only) never uses.
# NOTE: webgpu_dawn_maa.dll and DirectML.dll are hard-imported by MaaFramework/onnxruntime so MUST be kept!
EXCLUDED_MAA_DLLS = {
    "maawin32controlunit.dll",
    "maaioscontrolunit.dll",
    "maagamepadcontrolunit.dll",
    "maareplaycontrolunit.dll",
    "maarecordcontrolunit.dll",
    "maacustomcontrolunit.dll",
    "maatoolkit.dll",
    "vigemclient.dll",
    "xdb_client.dll",
    "dxcompiler.dll",
    "dxil.dll",
}

# Debug/diagnostic files stripped from self-contained .NET publish output
STRIPPED_DOTNET_FILES = {
    "createdump.exe",
    "mscordaccore.dll",
    "mscordaccore_amd64_amd64_10.0.1526.15703.dll",
    "mscordbi.dll",
    "clrgc.dll",
    "clrgcexp.dll",
}

# Standard library top-level directories/files excluded from python312.zip
EXCLUDED_STDLIB_NAMES = {
    "test",
    "tests",
    "idlelib",
    "tkinter",
    "turtledemo",
    "ensurepip",
    "venv",
    "pydoc_data",
    "site-packages",
    "lib2to3",
    "distutils",
    "__pycache__",
    "turtle.py",
    "antigravity.py",
    "this.py",
}

# DLLs inside host Python\DLLs\ excluded from embeddable runtime
EXCLUDED_PYTHON_DLLS = {
    "_tkinter.pyd",
    "tcl86t.dll",
    "tk86t.dll",
    "zlib1.dll",
    "sqlite3.dll",
    "_sqlite3.pyd",
    "libcrypto-3.dll",
    "libssl-3.dll",
    "_ssl.pyd",
    "_hashlib.pyd",
    "winsound.pyd",
    "py.ico",
    "pyc.ico",
    "pyd.ico",
}

# Exact third-party packages required by src/agent (zero MFW/Qt/test/dev bloat!)
AGENT_SITE_PACKAGES = (
    "maa",
    "strenum",
    "numpy",
    "numpy.libs",
    "hanzidentifier",
    "zhon",
)

OCR_MODEL_MAP = (
    ("resource/base/model/ocr", "ppocr_v5/zh_cn"),
    ("resource/resource_en/model/ocr", "ppocr_v4/en_us"),
    ("resource/resource_jp/model/ocr", "ppocr_v3/ja_jp"),
    ("resource/resource_tw/model/ocr", "ppocr_v3/zh_tw"),
)


def dotnet_env() -> dict[str, str]:
    env = os.environ.copy()
    env["NUGET_PACKAGES"] = str(NUGET_CACHE)
    env["DOTNET_CLI_HOME"] = str(DOTNET_HOME)
    env["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1"
    env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
    return env


def run_cmd(cmd: list[str], *, env: dict[str, str] | None = None, cwd: Path | None = None) -> None:
    print(f"[RUN] {' '.join(cmd)}")
    subprocess.run(cmd, env=env, cwd=str(cwd or REPO_ROOT), check=True)


def has_msvc_linker() -> bool:
    return shutil.which("link.exe") is not None


def cmd_test_core(_args: argparse.Namespace) -> int:
    env = dotnet_env()
    run_cmd([str(DOTNET_EXE), "build", str(REPO_ROOT / "tests" / "Haa.Core.Tests" / "Haa.Core.Tests.csproj"), "-c", "Release", "--source", str(NUGET_CACHE)], env=env)
    run_cmd([str(DOTNET_EXE), "run", "--project", str(REPO_ROOT / "tests" / "Haa.Core.Tests" / "Haa.Core.Tests.csproj"), "-c", "Release", "--no-build"], env=env)
    return 0


def cmd_test_wpf(_args: argparse.Namespace) -> int:
    env = dotnet_env()
    run_cmd([str(DOTNET_EXE), "build", str(REPO_ROOT / "tests" / "Haa.Wpf.Tests" / "Haa.Wpf.Tests.csproj"), "-c", "Release", "--source", str(NUGET_CACHE)], env=env)
    run_cmd([str(DOTNET_EXE), "run", "--project", str(REPO_ROOT / "tests" / "Haa.Wpf.Tests" / "Haa.Wpf.Tests.csproj"), "-c", "Release", "--no-build"], env=env)
    return 0


def assemble_embeddable_python(target_py_dir: Path, base_python_prefix: Path, site_packages_src: Path) -> None:
    """Builds a lean embeddable CPython 3.12 directory with python312.zip + minimal agent packages."""
    target_py_dir.mkdir(parents=True, exist_ok=True)

    # 1. Core Python executables & runtime DLLs
    for name in ("python.exe", "python3.dll", "python312.dll", "vcruntime140.dll", "vcruntime140_1.dll"):
        src = base_python_prefix / name
        if src.is_file():
            shutil.copy2(src, target_py_dir / name)

    # 2. Essential extension modules (.pyd / supporting .dll) from base_prefix/DLLs
    dlls_src = base_python_prefix / "DLLs"
    if dlls_src.is_dir():
        for item in sorted(dlls_src.iterdir()):
            if not item.is_file():
                continue
            low = item.name.lower()
            if low in EXCLUDED_PYTHON_DLLS or low.endswith(".pdb") or low.endswith(".cat"):
                continue
            if low.endswith((".pyd", ".dll")):
                shutil.copy2(item, target_py_dir / item.name)

    # 3. Compress minimal stdlib into python312.zip (eliminates ~4,300 loose files + Doc/test/tcl/idlelib)
    lib_src = base_python_prefix / "Lib"
    stdlib_zip = target_py_dir / "python312.zip"
    with zipfile.ZipFile(stdlib_zip, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
        for item in sorted(lib_src.rglob("*")):
            if not item.is_file():
                continue
            rel = item.relative_to(lib_src)
            if rel.parts[0] in EXCLUDED_STDLIB_NAMES:
                continue
            if any(part in ("__pycache__", "test", "tests") for part in rel.parts):
                continue
            if item.suffix in (".pyc", ".pyo", ".exe", ".dll", ".pyd", ".chm", ".txt") and rel.parts[0] != "encodings":
                if item.suffix != ".py":
                    continue
            if item.suffix == ".py":
                zf.write(item, rel.as_posix())

    # 4. Write python312._pth so embeddable Python finds python312.zip, site-packages, app root, and agent/
    (target_py_dir / "python312._pth").write_text(
        "python312.zip\n.\nLib\\site-packages\n..\\..\n..\\..\\agent\n",
        encoding="utf-8",
    )

    # 5. Copy ONLY exact agent third-party packages (and EXCLUDE maa/bin + numpy tests/headers/static libs!)
    dst_site = target_py_dir / "Lib" / "site-packages"
    dst_site.mkdir(parents=True, exist_ok=True)
    for pkg in AGENT_SITE_PACKAGES:
        src_pkg = site_packages_src / pkg
        if not src_pkg.exists():
            continue
        dst_pkg = dst_site / pkg
        if src_pkg.is_file():
            shutil.copy2(src_pkg, dst_pkg)
            continue

        def _ignore(directory: str, names: list[str]) -> set[str]:
            ignored: set[str] = set()
            dir_path = Path(directory)
            for n in names:
                low = n.lower()
                # Skip duplicate 87 MB maa/bin native DLLs (shared from dist/HAA root!)
                if dir_path.name == "maa" and low == "bin":
                    ignored.add(n)
                elif low == "lib" and dir_path.name == "_core":
                    ignored.add(n)
                elif low in ("__pycache__", "tests", "testing", "doc", "docs", "include", "f2py", "distutils", "typing"):
                    ignored.add(n)
                elif low.endswith((".pyc", ".pyo", ".pdb", ".h", ".a", ".lib", ".pyi", ".c", ".cpp", ".pxd")):
                    ignored.add(n)
            return ignored

        shutil.copytree(src_pkg, dst_pkg, ignore=_ignore, dirs_exist_ok=True)

    # 6. Pre-compile .pyc bytecode inside site-packages for faster cold Agent start
    compileall.compile_dir(str(dst_site), quiet=2, force=False)


def copy_shared_maa_dlls(maa_bin_src: Path, dist_root: Path) -> list[str]:
    copied: list[str] = []
    for item in sorted(maa_bin_src.iterdir()):
        if not item.is_file():
            continue
        low = item.name.lower()
        if not low.endswith(".dll"):
            continue
        if low in EXCLUDED_MAA_DLLS:
            continue
        shutil.copy2(item, dist_root / item.name)
        copied.append(item.name)
    return copied


def stage_assets(repo_assets: Path, dist_assets: Path) -> None:
    dist_assets.mkdir(parents=True, exist_ok=True)

    # Top-level interface.json, announcement.md & optimized icon.png
    for fname in ("interface.json", "announcement.md", "icon.png"):
        src = repo_assets / fname
        if src.is_file():
            shutil.copy2(src, dist_assets / fname)

    # Copy index/, data/, resource/ (NEVER copy 262 MB MaaCommonAssets!)
    for sub in ("index", "data", "resource"):
        src_sub = repo_assets / sub
        if src_sub.is_dir():
            shutil.copytree(
                src_sub,
                dist_assets / sub,
                ignore=shutil.ignore_patterns(".gitignore", "__pycache__", "*.pyc"),
                dirs_exist_ok=True,
            )

    # Sync exact 4 required OCR models from assets/MaaCommonAssets/OCR
    ocr_root = repo_assets / "MaaCommonAssets" / "OCR"
    for rel_dst, rel_src in OCR_MODEL_MAP:
        src_dir = ocr_root / rel_src
        dst_dir = dist_assets / rel_dst
        if src_dir.is_dir():
            shutil.copytree(
                src_dir,
                dst_dir,
                ignore=shutil.ignore_patterns("README.md", ".gitignore"),
                dirs_exist_ok=True,
            )


def stage_agent(repo_agent: Path, dist_agent: Path) -> None:
    shutil.copytree(
        repo_agent,
        dist_agent,
        ignore=shutil.ignore_patterns("__pycache__", "*.pyc", "*.pyo", "requirements.txt"),
        dirs_exist_ok=True,
    )
    compileall.compile_dir(str(dist_agent), quiet=2, force=False)


def write_docs_and_filelist(dist_root: Path, version: str) -> list[str]:
    lic_src = REPO_ROOT / "LICENSE"
    if lic_src.is_file():
        shutil.copy2(lic_src, dist_root / "LICENSE.txt")
    else:
        (dist_root / "LICENSE.txt").write_text("GNU General Public License v3.0\n", encoding="utf-8")

    (dist_root / "THIRD_PARTY_NOTICES.md").write_text(
        "# Third-Party Notices\n\n"
        "- MAH / MaaAssistantHousamo (MIT)\n"
        "- MaaFramework (LGPL-3.0)\n"
        "- HandyControls (MIT)\n"
        "- gong-wpf-dragdrop (BSD-3-Clause)\n"
        "- Python 3.12 (PSF License)\n"
        "- NumPy (BSD-3-Clause)\n"
        "- hanzidentifier / zhon (MIT)\n\n"
        "## Application Icon Notice\n\n"
        "The application icon (`assets/icon.png`, `src/Haa.Wpf/Assets/haa.png`, "
        "`src/Haa.Wpf/Assets/haa.ico`, and icons embedded in compiled binaries) is cropped "
        "with permission from fanart by 苦咖喱 (https://x.com/bitteracurry), "
        "(C) bitteracurry, All Rights Reserved, and is EXCLUDED from the GNU GPL v3.0 license.\n\n"
        "Permission is granted solely for this official HAA project to use the cropped headshot "
        "as its application icon. Secondary modification (二次修改), splitting/extracting (拆分), "
        "sublicensing/re-authorizing to third parties (再授权给别人), and commercial use (商用) "
        "are strictly prohibited.\n",
        encoding="utf-8",
    )

    (dist_root / "README.txt").write_text(
        f"HAA {version}\n"
        "双击 HAA.exe 启动客户端。\n"
        "用户配置保存在 config/haa.json，周常状态保存在 data/state.json，日志保存在 debug/。\n",
        encoding="utf-8",
    )

    managed = sorted(
        p.relative_to(dist_root).as_posix()
        for p in dist_root.rglob("*")
        if p.is_file() and p.name.lower() != "filelist.txt"
    )
    (dist_root / "filelist.txt").write_text("\n".join(managed) + "\n", encoding="utf-8")
    return managed


def create_zip_archive(dist_root: Path, zip_path: Path) -> Path:
    zip_path.parent.mkdir(parents=True, exist_ok=True)
    if zip_path.exists():
        zip_path.unlink()
    with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
        for f in sorted(dist_root.rglob("*")):
            if f.is_file():
                rel = f.relative_to(dist_root).as_posix()
                zf.write(f, f"HAA/{rel}")
    return zip_path


def create_resource_zip_archive(dist_root: Path, zip_path: Path) -> Path:
    zip_path.parent.mkdir(parents=True, exist_ok=True)
    if zip_path.exists():
        zip_path.unlink()
    assets_dir = dist_root / "assets"
    with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
        for f in sorted(assets_dir.rglob("*")):
            if f.is_file():
                rel = f.relative_to(dist_root).as_posix()
                zf.write(f, rel)
    return zip_path


def cmd_build(args: argparse.Namespace) -> int:
    env = dotnet_env()
    dist_root = Path(args.output).resolve()
    if dist_root.exists():
        shutil.rmtree(dist_root)
    dist_root.mkdir(parents=True, exist_ok=True)

    # 1. Publish Haa.Wpf self-contained win-x64 compressed single-file (keeps native DLLs beside HAA.exe for fast startup)
    run_cmd([
        str(DOTNET_EXE), "publish",
        str(REPO_ROOT / "src" / "Haa.Wpf" / "Haa.Wpf.csproj"),
        "-c", "Release",
        "-r", "win-x64",
        "--self-contained", "true",
        "-p:PublishSingleFile=true",
        "-p:EnableCompressionInSingleFile=true",
        "-p:IncludeNativeLibrariesForSelfExtract=false",
        "-p:PublishReadyToRun=false",
        "-p:DebugType=none",
        "-p:DebugSymbols=false",
        f"-p:Version={args.version}",
        "--source", str(NUGET_CACHE),
        "-o", str(dist_root),
    ], env=env)

    # Strip unneeded diagnostic binaries & PDBs from .NET publish output
    for item in list(dist_root.rglob("*")):
        if not item.is_file():
            continue
        low = item.name.lower()
        if low in STRIPPED_DOTNET_FILES or low.endswith(".pdb") or "diasymreader" in low or "mscordaccore" in low:
            item.unlink(missing_ok=True)

    # 2. Publish single-file HAA.Updater.exe (NativeAOT when available, else trimmed compressed single-file)
    updater_dir = dist_root / "updater"
    updater_dir.mkdir(parents=True, exist_ok=True)
    use_aot = bool(args.aot or has_msvc_linker())
    if use_aot:
        run_cmd([
            str(DOTNET_EXE), "publish",
            str(REPO_ROOT / "src" / "Haa.Updater" / "Haa.Updater.csproj"),
            "-c", "Release",
            "-r", "win-x64",
            "--self-contained", "true",
            "-p:PublishAot=true",
            "-p:InvariantGlobalization=true",
            "-p:DebugType=none",
            "-p:DebugSymbols=false",
            "--source", str(NUGET_CACHE),
            "-o", str(updater_dir),
        ], env=env)
    else:
        run_cmd([
            str(DOTNET_EXE), "publish",
            str(REPO_ROOT / "src" / "Haa.Updater" / "Haa.Updater.csproj"),
            "-c", "Release",
            "-r", "win-x64",
            "--self-contained", "true",
            "-p:PublishSingleFile=true",
            "-p:PublishTrimmed=true",
            "-p:IncludeNativeLibrariesForSelfExtract=true",
            "-p:EnableCompressionInSingleFile=true",
            "-p:InvariantGlobalization=true",
            "-p:DebugType=none",
            "-p:DebugSymbols=false",
            "--source", str(NUGET_CACHE),
            "-o", str(updater_dir),
        ], env=env)

    # Keep strictly HAA.Updater.exe inside updater/ (strip stray pdbs if any)
    for item in list(updater_dir.iterdir()):
        if item.is_file() and item.name.lower() != "haa.updater.exe":
            item.unlink(missing_ok=True)

    # 3. Copy single shared set of MaaFramework native DLLs into dist/HAA root
    maa_bin = VENV_SITE / "maa" / "bin"
    copied_dlls = copy_shared_maa_dlls(maa_bin, dist_root)
    print(f"[INFO] Copied {len(copied_dlls)} shared MaaFramework native DLLs to {dist_root}")

    # 4. Copy MaaAgentBinary (ADB touch helpers; omit unused 12.3 MB minicap since Default screencap disables it)
    agent_bin_src = VENV_SITE / "MaaAgentBinary"
    if agent_bin_src.is_dir():
        shutil.copytree(
            agent_bin_src,
            dist_root / "MaaAgentBinary",
            ignore=shutil.ignore_patterns("minicap"),
            dirs_exist_ok=True,
        )

    # 5. Stage assets + OCR models + agent
    stage_assets(REPO_ROOT / "assets", dist_root / "assets")
    stage_agent(REPO_ROOT / "src" / "agent", dist_root / "agent")

    # 6. Assemble lean embeddable CPython 3.12 runtime
    base_prefix = Path(sys.base_prefix)
    assemble_embeddable_python(dist_root / "runtime" / "python", base_prefix, VENV_SITE)

    # 7. Docs + filelist.txt
    managed = write_docs_and_filelist(dist_root, args.version)

    total_bytes = sum(p.stat().st_size for p in dist_root.rglob("*") if p.is_file())
    print(f"[DONE] Unpacked bundle: {len(managed) + 1} files, {total_bytes / (1024 * 1024):.2f} MB -> {dist_root}")

    if not args.no_zip:
        zip_path = dist_root.parent / f"HAA-{args.version}-win-x64.zip"
        create_zip_archive(dist_root, zip_path)
        zip_mb = zip_path.stat().st_size / (1024 * 1024)
        sha256 = hashlib.sha256(zip_path.read_bytes()).hexdigest()
        print(f"[DONE] ZIP archive: {zip_mb:.2f} MB -> {zip_path} (sha256={sha256[:16]}...)")

        res_ver = "v1.0.0"
        iface_path = dist_root / "assets" / "interface.json"
        if iface_path.is_file():
            try:
                res_ver = str(json.loads(iface_path.read_text(encoding="utf-8")).get("version") or res_ver).strip()
            except Exception:
                pass
        res_zip_path = dist_root.parent / f"HAA-resource-{res_ver}.zip"
        create_resource_zip_archive(dist_root, res_zip_path)
        res_mb = res_zip_path.stat().st_size / (1024 * 1024)
        res_sha = hashlib.sha256(res_zip_path.read_bytes()).hexdigest()
        print(f"[DONE] Resource ZIP: {res_mb:.2f} MB -> {res_zip_path} (sha256={res_sha[:16]}...)")

        sums_path = dist_root.parent / "SHA256SUMS.txt"
        sums_path.write_text(
            f"{sha256}  {zip_path.name}\n{res_sha}  {res_zip_path.name}\n",
            encoding="utf-8",
        )
        print(f"[DONE] Checksums -> {sums_path}")

    return 0


def cmd_test_all(args: argparse.Namespace) -> int:
    cmd_test_core(args)
    cmd_test_wpf(args)
    run_cmd([str(VENV_PYTHON), "-m", "unittest", "discover", "-s", str(REPO_ROOT / "tests" / "agent"), "-t", str(REPO_ROOT / "tests" / "agent"), "-q"])
    run_cmd([str(VENV_PYTHON), "-m", "unittest", "discover", "-s", str(REPO_ROOT / "tests" / "Haa.Updater.Tests"), "-q"])
    run_cmd([str(VENV_PYTHON), "-m", "unittest", "discover", "-s", str(REPO_ROOT / "tests" / "tools"), "-p", "test_*.py", "-q"])
    return 0


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description="HAA pure Python build & test CLI")
    sub = parser.add_subparsers(dest="command", required=True)

    sub.add_parser("test-core", help="Build and run Haa.Core.Tests")
    sub.add_parser("test-wpf", help="Build and run Haa.Wpf.Tests")
    sub.add_parser("test-all", help="Run all C# and Python test suites")

    p_build = sub.add_parser("build", help="Build lean portable HAA distribution")
    p_build.add_argument("--version", default="2.0.0", help="Package version string")
    p_build.add_argument("--output", default=str(REPO_ROOT / "dist" / "HAA"), help="Output bundle directory")
    p_build.add_argument("--no-zip", action="store_true", help="Skip creating ZIP archive")
    p_build.add_argument("--aot", action="store_true", help="Force NativeAOT for HAA.Updater")

    args = parser.parse_args(argv)
    if args.command == "test-core":
        return cmd_test_core(args)
    if args.command == "test-wpf":
        return cmd_test_wpf(args)
    if args.command == "test-all":
        return cmd_test_all(args)
    if args.command == "build":
        return cmd_build(args)
    return 1


if __name__ == "__main__":
    raise SystemExit(main())

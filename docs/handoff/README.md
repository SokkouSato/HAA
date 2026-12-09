# HAA 架构重构与性能轻量化 Handoff 总入口

> **用途**：供新会话直接接手实施。已拆分 4 份专题文档，**按需阅读，勿盲目通读旧大文件**。  
> **创建日期**：2026-12-08  
> **目标工作区**：`d:\agywork\HAA`（干净 `main@67dcd9c`，无未提交改动，无 remote）

---

## 1. 已敲定的核心架构决策（用户已全部确认）

| 决策项 | 已定方案 |
|---|---|
| **总体架构** | **方案 A（真·MAA 两层架构）**：C# WPF (`HAA.exe`) 同进程直调原生 `MaaFramework.dll` + `MaaAdbControlUnit.dll` + `MaaAgentClient.dll`；**彻底删除整个 `MAH-UI` (MFW) 中间层和 JSON-RPC**；Python **仅**作为 MaaFramework Agent 运行现有 `agent`（~6,500 行游戏自定义动作/识别，保留 239 项单元测试）。 |
| **资源协议** | **兼容 `interface.json`（ProjectInterface V2）**，方便后续同步上游/新活动资源包；仅对「启动游戏 (`Startup.Entry`)」提供 MAA 同款专属启动+连接设置面板，其余任务由通用 Schema 表单驱动。 |
| **WPF 技术底座** | **视觉与交互对标原版 MAA v6.23.2**（保留 `HandyControls 3.7.0` 白底轻边框/橙黄主题/四页导航/首页三栏/双态右对齐齿轮/分节搜索设置页）；**MVVM 改用零依赖现代原生实现**（`ObservableObject` + `AsyncRelayCommand`，**彻底移除 `Stylet 1.3.7` 与 `CalcBinding`**）。 |
| **配置格式** | **选项 4A**：放弃 MFW 的 `configs/c_<uuid>.json` 与加密树，改用 MAA 风格干净单文件 **`config/haa.json`**（支持多方案 `profiles` + `.bak` 自动备份 + 一次性旧配置迁移），保留 `data/state.json` 的 `HAA` 周常状态。 |
| **仓库目录** | 统一整理为现代 monorepo：`src/{Haa.Core, Haa.Wpf, Haa.Updater, agent}` + `assets/` + `tests/` + `tools/` + `docs/`，发行包内同样去 `MAH-GUI-Preview` 命名。 |
| **性能与体积目标** | 冷启动至可交互 **< 150 ms**（现 4.5–7.6 s）；改选项/勾选 **< 1 ms**（>100x）；发行包解压体积 **~250–300 MB**（现 683–716 MB，减重 >50%）；ZIP **~120–145 MB**（现 339.6 MB）。 |

---

## 2. 文档导航（按阶段按需读取）

1. [01-target-layout.md](01-target-layout.md) — 仓库目录重排映射、旧 MFW 清理清单、发行目录结构与迁移规则。
2. [02-core-and-maa-interop.md](02-core-and-maa-interop.md) — `Haa.Core` 六模块设计、`haa.json` 结构、`MaaFramework` 薄 P/Invoke 边界、MAA 式模拟器发现、任务执行防死锁及 `agent` 提速点。
3. [03-wpf-ui-rewrite.md](03-wpf-ui-rewrite.md) — `Haa.Wpf` 重写规范、MAA 视觉/交互要点，以及**必须根治的 5 类已定位崩溃与 UX 缺陷**。
4. [04-packaging-and-perf.md](04-packaging-and-perf.md) — NativeAOT 更新器、Embeddable CPython、共享唯一份 `MaaFramework` DLL、PNG 无损瘦身与量化验收门禁。

---

## 3. 硬约束与本地环境

### 严禁触碰的目录
- `D:\MAH`（严禁读写）
- `d:\dshwork\HAA`（旧工作区来源，严禁修改）
- `D:\dshwork\_reference\MaaAssistantArknights\src\MaaWpfGui`（**只读**参考源码，原版 MAA v6.23.2）
- `d:\agywork\_legacy_mah_backup`（旧工作区归档留底，未获用户明确指令前不删除）

### 本地离线工具链（已验证就绪）
- **.NET SDK**：系统全局无 SDK（仅 Runtime 6/8/10），必须使用 **`d:\agywork\HAA\.tools\dotnet\dotnet.exe`**（`10.0.404`），并设置 `NUGET_PACKAGES=d:\agywork\HAA\.tools\nuget`、`DOTNET_CLI_HOME=d:\agywork\HAA\.tools\dotnet-home`。
  - `.tools\nuget` 已离线缓存：`handycontrols`、`gong-wpf-dragdrop`、`microsoft.dotnet.ilcompiler`、`runtime.win-x64.microsoft.dotnet.ilcompiler`、`microsoft.netcore.app.runtime.win-x64`、`microsoft.windowsdesktop.app.runtime.win-x64` 等。
- **Python 虚拟环境**：**`d:\agywork\HAA\.venv\Scripts\python.exe`**（Python 3.12.4，**零 Qt**，`MaaFw v6.0.0`，已含 `pytest`、`pyyaml`、`hanzidentifier`、`numpy`、`loguru`）。
- **pytest 注意**：系统默认 `%TEMP%` 存在历史沙盒 ACL 残留，运行 `pytest` 须加 `--basetemp=d:\agywork\HAA\.tools\pytest-tmp -p no:cacheprovider`。
- **测试边界**：所有自动化测试不得启动真实游戏任务、真实关机或真实外部完成后程序。

### 迁回基线（`main@67dcd9c` 实测）
- `tools/haa_build.py sync`：通过
- `tools/haa_build.py test-wpf`：0 警告 / 0 错误，83/83
- `MAH-UI` pytest：337 passed（待删除 MFW 后由 `Haa.Core.Tests` 接管）
- `HAA-Updater.Tests`：20/20
- `tools/tests`：158/158
- `MAH/tests`：239 tests OK（必须全程保持全绿！）

---

## 4. 建议实施顺序（每阶段独立验收 + 独立 commit）

1. **Stage 1：目录整理与解决方案骨架**（按 `01-target-layout.md` 建 `HAA.sln` + `src/agent` + `assets` + `tests/agent` + `docs`，先跑通 `tests/agent` 239 项测试全绿）。
2. **Stage 2：构建 `Haa.Core` + 精简 `src/agent` 性能**（按 `02-core-and-maa-interop.md` 实现 `Interface`/`Config`/`Maa`/`Emulator`/`Runner`/`Update`，跑通 `Haa.Core.Tests` 与真实 `MaaFramework.dll` + `Agent` 烟测）。
3. **Stage 3：从零重写 `Haa.Wpf`**（按 `03-wpf-ui-rewrite.md` 实现 MAA 风格四页 UI，跑通 `Haa.Wpf.Tests` + 真实启动耗时与无崩溃验证）。
4. **Stage 4：删除旧 `MAH-UI` / 旧 `HAA-WPF`，完成瘦身打包与全量验证**（按 `04-packaging-and-perf.md` 落地 NativeAOT `Haa.Updater`、Embeddable Python、共享 DLL、PNG 瘦身、`verify_portable.py` 完整门禁）。

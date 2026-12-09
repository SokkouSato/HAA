# 01 · 仓库目录重排与遗留清理映射

> 目标：消除 `MAH` / `MAH-UI` / `HAA-WPF` / `MAH-GUI-Preview` 拼接痕迹，统一为单一清晰 monorepo 与发行目录。

---

## 1. 目标源码树结构（`d:\agywork\HAA`）

```text
d:\agywork\HAA\
├── HAA.sln                         # 包含 Haa.Core / Haa.Wpf / Haa.Updater / Haa.Core.Tests / Haa.Wpf.Tests
├── src\
│   ├── Haa.Core\                   # 纯 C# 核心库（net10.0-windows 或 net10.0，零 WPF 依赖）
│   ├── Haa.Wpf\                    # 全新原生 WPF 客户端（net10.0-windows，AssemblyName=HAA）
│   ├── Haa.Updater\                # 独立 NativeAOT 更新器（AssemblyName=HAA.Updater）
│   └── agent\                      # 迁移自 MAH\agent\（Python 自定义动作/识别，~6,500 行）
├── assets\                         # 统一游戏资源目录（迁移自 MAH\assets\ + runtime-assets\）
│   ├── interface.json              # 主协议文件（agent.child_args 指向相对路径 agent/main.py）
│   ├── icon.png                    # 压缩优化后的应用图标（原 5.72 MB → < 150 KB）
│   ├── resource\
│   │   ├── base\                   # 管线、模型、image（合并 runtime-assets 4,272 张 AR/角色模板）
│   │   ├── resource_en\
│   │   ├── resource_tw\
│   │   └── resource_jp\
│   └── data\
│       └── auto_combat\            # 迁移自 MAH\assets\data\auto_combat（default/flower 预设）
├── tests\
│   ├── Haa.Core.Tests\
│   ├── Haa.Wpf.Tests\
│   ├── Haa.Updater.Tests\          # 迁移自 HAA-Updater.Tests\
│   ├── agent\                      # 迁移自 MAH\tests\（239 项测试）
│   └── tools\                      # 迁移自 tools\tests\
├── tools\                          # 纯 Python 3.12 构建、OTA、验证、PNG 优化工具
├── docs\                           # 迁移自根目录的工作记录/设计矩阵 + 本 handoff/
├── dist\                           # [gitignored] 本地发行输出
├── .tools\                         # [gitignored] 本地 .NET 10 SDK & NuGet 缓存
├── .venv\                          # [gitignored] 本地 Python 开发/测试虚拟环境
├── .gitignore
└── README.md
```

---

## 2. 迁移与清理映射表

| 当前路径 | 处置方式 | 说明 |
|---|---|---|
| `MAH\agent\` | `git mv` → `src\agent\` | 保持内部包结构不变，兼容 `agent/main.py` 入口 |
| `MAH\assets\` + `runtime-assets\` | 合并 → `assets\` | `runtime-assets\{ar,character}` 直接并入 `assets\resource\base\image\`，避免构建期再做 overlay 拼接；保留 `assets\resource\base\interface_zh.json` 等多语文件结构以便同步上游 |
| `MAH\tests\` | `git mv` → `tests\agent\` | 更新测试中指向 `MAH/assets`、`MAH/agent` 的路径常量；必须维持全部 239 项测试全绿 |
| `HAA-Updater\` | `git mv` → `src\Haa.Updater\` | 改造为 NativeAOT 单文件构建，并更新受保护路径前缀（适配新发行目录） |
| `HAA-Updater.Tests\` | `git mv` → `tests\Haa.Updater.Tests\` | 更新二进制路径断言，20 项回归全绿 |
| `HAA-WPF\`、`HAA-WPF.Tests\` | 新建 `src\Haa.Core` + `src\Haa.Wpf` 后删除旧目录 | 旧代码仅作业务细节参考（如 `TaskOptionDraft` 契约、`UpdateService` 协议），不沿用其 `Stylet`/跨线程架构 |
| `MAH-UI\` | **在 Stage 4 彻底删除** | 整个 MFW 后端（`task_flow.py` 166 KB、`notice.py`、`speedrun/`、`hotkey_manager.py`、`crypto.py`、`haa_bridge.py` 等）全部退役 |
| `MAH-GUI-Preview\` | **彻底废弃** | 开发运行直接以 `Haa.Wpf` 输出目录 + 目录链接/同步的 `assets/` + `agent/` 运行 |
| 根目录 5 份中文历史 `.md` | 归档至 `docs\archive\` | 根目录仅保留 `README.md` 与简洁 `.gitignore` |

---

## 3. 发行包目录结构（`dist\HAA\`）

彻底摆脱 `MAH-GUI-Preview\`、`MAH-UI\` 命名，向原版 MAA 目录看齐：

```text
HAA\
├── HAA.exe                         # 唯一用户入口（自包含 win-x64 WPF）
├── *.dll                           # .NET 10 WPF 运行时 + 唯一一份 MaaFramework 原生 DLL
├── assets\                         # interface.json / resource / data/auto_combat
├── agent\                          # Python 自定义动作与识别（src/agent 同步副本）
├── runtime\
│   └── python\                     # Embeddable CPython 3.12 + 极简 agent 依赖（不含重复原生 DLL）
├── updater\
│   └── HAA.Updater.exe             # NativeAOT 单文件（~3 MB，1 个文件）
├── config\                         # [用户数据，更新保留] haa.json / haa.json.bak
├── data\                           # [用户数据，更新保留] state.json / 用户自定义预设
├── debug\                          # [用户数据，更新保留] gui.log / maafw.log / 按天清理截图
├── filelist.txt                    # 完整包文件清单
├── MAA-LICENSE.txt / THIRD_PARTY_NOTICES.md / README.txt
```

### 更新器受保护路径规则（同步修改 `src\Haa.Updater`）
仅保护安装根下的已知运行态前缀：`config/`、`data/`（旧 `filelist.txt` 记录的内置预设可更新，用户新增预设保留）、`debug/`、`log/`、`update/`，绝不再按任意深度匹配子目录名。

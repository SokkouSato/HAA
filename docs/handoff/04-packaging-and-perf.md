# 04 · 构建、轻量化（>50%）与提速（100x）验收门禁

> 构建与验证工具继续采用 **纯 Python 3.12 标准库**（`tools/haa_build.py`、`tools/verify_portable.py`、`tools/pending_update_probe.py`），不引入任何 `.ps1`/`.bat`/7-Zip/Qt。

---

## 1. 发行包 >50% 轻量化改造清单（实测基线 683–716 MB → 目标 ~250–300 MB）

| 优化项 | 改造做法 | 预计减重 |
|---|---|---:|
| **1. Embeddable CPython 替代宿主机整树复制** | `tools/haa_build.py` 改用官方 `python-3.12.x-embed-amd64.zip`（含 `python312.zip`）组装 `runtime/python/`，彻底消除 `Doc/`(52.1 MB)、`Lib/test/`(27.1 MB)、`tcl/`(6.65 MB)、`ensurepip`/`idlelib`/`include`/`libs` | **-105 ~ -110 MB**（-4,300 文件） |
| **2. 纯净 `agent` 依赖 + 共用唯一份 `MaaFramework` DLL** | 1. 发行包仅打包 `src/agent` 运行所需的极简包（`maa` Python 封装、`MaaAgentBinary`、`numpy`、`hanzidentifier`、`zhon`；移除全部 MFW 死依赖：`pywin32`/`wmi` 18.8 MB、`cryptography` 12.1 MB、`pip` 10.9 MB、`pygments` 8.1 MB、`_pytest` 3.3 MB、`PIL` 14.1 MB、`chardet`/`requests`/`croniter`/`bs4`/`psutil`/`markdown`/`keyboard`/`loguru`）。<br>2. 87 MB 的 `MaaFramework` 原生 DLL（`onnxruntime_maa.dll`、`DirectML.dll`、`opencv_world4_maa.dll`、`MaaFramework.dll` 等）**只放根目录一份**，C# 宿主与 Python Agent 共用（通过 `MAAFW_BINARY_PATH` 或 `python312._pth` 指向同一目录），并剔除 HAA 永不用的 `MaaWin32`/`MaaIOS`/`MaaGamepad`/`MaaReplay`/`MaaRecord` 控制单元 DLL。<br>3. **预编译 `.pyc` 字节码**，去掉 `PYTHONDONTWRITEBYTECODE=1`，缩短 Agent 冷启动。 | **-80 ~ -95 MB**（-4,600 文件） |
| **3. `Haa.Updater` 改为 NativeAOT 单文件** | `src/Haa.Updater/Haa.Updater.csproj` 开启 `<PublishAot>true</PublishAot>`、`<InvariantGlobalization>true</InvariantGlobalization>`（`.tools/nuget` 已缓存 `ilcompiler`），从 76.9 MB / 191 文件压成单个 ~3 MB 原生 `HAA.Updater.exe`。同步更新 `UpdateService` 暂存核验（只需校验 `HAA.Updater.exe` 无重解析点）。 | **-73 MB**（-190 文件） |
| **4. `Haa.Wpf` 产物与图标瘦身** | `TargetFramework=net10.0-windows`（去掉 22.5 MB `Microsoft.Windows.SDK.NET.dll`）、`<SatelliteResourceLanguages>zh-Hans;zh-Hant;en;ja</SatelliteResourceLanguages>`（-8 MB）、发布关闭调试符号 `DiaSymReader`/`mscordaccore`/`mscordbi`（-6 MB）、开启 `PublishReadyToRun=true` 加速冷启动；`assets/icon.png` 由 5.72 MB 压至 < 150 KB。 | **-40 ~ -43 MB**（-140 文件） |
| **5. `assets/resource/base/image` 4,272 张 PNG 无损优化** | 批量将 32-bit RGBA PNG 转为 24-bit RGB + 无损优化压缩（OpenCV `IMREAD_COLOR` 匹配不使用 Alpha），写一次性工具脚本处理并跑完 `tests/agent` 239 项全量回归确保识别准确率 0 变化。 | **-35 ~ -55 MB** |
| **合计** | 解压树 **683–716 MB → ~250–300 MB**；ZIP **339.6 MB → ~120–145 MB**；文件数 **13,944 → ~4,600** | **减重 >55%，文件数 -67%** |

---

## 2. 性能量化验收表（必测并记录对比数据）

| 指标 | 改造前基线 | 改造后门禁 | 测量方法 |
|---|---:|---:|---|
| 冷启动至首页任务/选项完全可交互 | 4,540 – 7,590 ms | **< 200 ms**（目标 < 150 ms） | 发行包默认 TEMP 启动打点到首帧 `ContentRendered` |
| 修改任意下拉/输入项响应 | 450 ms + RPC + 重建列表 | **< 5 ms**（目标 < 1 ms）且 **0 弹窗 / 0 未处理异常** | WPF 自动化测试往返修改所有 5 类选项 |
| ADB / 模拟器自动检测（在线） | 易为空 / 6–16 s | **< 200 ms** | `EmulatorDetector` 实机/伪进程基准 |
| `src/agent` 导入耗时（热） | 660.6 ms | **< 60 ms** | `python -X importtime` 实测 |
| 便携包解压体积 / ZIP 体积 | ~700 MB / 339.6 MB | **< 350 MB / < 170 MB** | `verify_portable.py` 统计 |
| 发行包禁用资产门禁 | 0 Qt / 0 脚本 | **0 Qt / 0 `.ps1/.bat/.cmd` / 0 `pytest`/`pip`/`wmi`/`cryptography`** | `verify_portable.py` 硬失败检查 |

---

## 3. 全量验证命令清单（完工前必须全部实跑通过）

```powershell
# 统一离线 .NET 环境变量
$env:DOTNET_CLI_HOME = 'd:\agywork\HAA\.tools\dotnet-home'
$env:NUGET_PACKAGES  = 'd:\agywork\HAA\.tools\nuget'
$dotnet = 'd:\agywork\HAA\.tools\dotnet\dotnet.exe'
$py     = 'd:\agywork\HAA\.venv\Scripts\python.exe'

# 1. 全量 .NET Release 构建（0 警告 / 0 错误）
& $dotnet build .\HAA.sln -c Release

# 2. C# 核心与 WPF 回归测试
& $py .\tools\haa_build.py test-core
& $py .\tools\haa_build.py test-wpf

# 3. 游戏管线与自定义动作回归（原 MAH 239 项，必须 100% 全绿）
& $py -m unittest discover -s .\tests\agent -q

# 4. NativeAOT 更新器安全/回滚/OTA 回归（20+ 项）
& $py -m unittest discover -s .\tests\Haa.Updater.Tests -q

# 5. 构建与验证工具回归
& $py -m unittest discover -s .\tests\tools -p "test_*.py" -q

# 6. 正式打便携包并跑完完整隔离验证（含默认 TEMP 直接启动 HAA.exe、迁移与 OTA）
& $py .\tools\haa_build.py build --version 0.3.0
& $py .\tools\verify_portable.py
& $py .\tools\pending_update_probe.py
```

*(注：若在测试中用到 `pytest`，务必传 `--basetemp=d:\agywork\HAA\.tools\pytest-tmp -p no:cacheprovider` 避开系统 `%TEMP%` 遗留 ACL。)*

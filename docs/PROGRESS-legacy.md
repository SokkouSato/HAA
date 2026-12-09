# HAA 架构重构实施进度记录

> 架构基线：`docs/handoff/README.md`（方案 A：C# WPF 同进程直调原生 `MaaFramework` + Python 仅作为 Agent）

## Stage 1：目录整理与解决方案骨架（已完成）

- **目录重排**：
  - `MAH/agent` → `src/agent`（更新 `proj_path.py` 与 `main.py` 兼容源码/打包双布局与 `assets/data/auto_combat`）
  - `MAH/assets` + `runtime-assets/{ar,character}` + `MAH/data/auto_combat` → 合并至 `assets/`，`assets/interface.json` 的 `agent.child_args` 调整为 `["agent/main.py"]`
  - `MAH/tests` → `tests/agent`
  - `HAA-Updater` → `src/Haa.Updater`；`HAA-Updater.Tests` → `tests/Haa.Updater.Tests`
  - `tools/tests` → `tests/tools`
  - 根目录 6 份历史中文文档归档至 `docs/archive/`
- **解决方案骨架**：
  - 新建 `HAA.sln`，纳入 `src/Haa.Core`（零 WPF 依赖）、`src/Haa.Wpf`（移除 `Stylet` 与 `CalcBinding`，仅保留 `HandyControls 3.7.0` + `gong-wpf-dragdrop 4.0.0`）、`src/Haa.Updater`、`tests/Haa.Core.Tests`、`tests/Haa.Wpf.Tests`。
- **Stage 1 验收结果**：
  - `dotnet build HAA.sln -c Release`：0 警告 / 0 错误
  - `tests/agent`：**239/239 OK**
  - `tests/Haa.Updater.Tests`：**20/20 OK**
  - `Haa.Core.Tests` / `Haa.Wpf.Tests` 骨架冒烟：全部通过

## Stage 2：构建 `Haa.Core` + 精简 `src/agent` 性能（已完成）

- **`Haa.Core` 六大高内聚模块（零 WPF 依赖）**：
  - `Haa.Core.Interface`：`InterfaceLoader`（解析 `interface.json` V2 与 `$key` 多语缓存）、`OptionCompiler`（完整支持 `select`/`switch`/`checkbox`/`input` 含 `verify` 正则与 `pipeline_type` 类型转换、`show` 优先 `HAA` 回退 `MAH`、嵌套子项编译忽略未激活分支但存储保留历史值）、`PresetRepository`。
  - `Haa.Core.Config`：`HaaConfig` 单文件模型、`ConfigStore`（200 ms 防抖原子写盘 + `.bak` 自动回退）、`LegacyConfigMigrator`（一次性迁移旧 `multi_config.json` / `ui-settings.json`）。
  - `Haa.Core.Maa`：`MaaNative` 薄 `[LibraryImport]` P/Invoke（原生直调 `MaaFramework.dll` + `MaaAgentClient.dll`，`UInt64` 原始位掩码无枚举陷阱、零拷贝 `MaaImageBuffer` 原始 BGR 帧）、`IMaaSession` / `NativeMaaSession`。
  - `Haa.Core.Emulator`：`EmulatorDiscovery` 四阶段 MAA 式发现（运行进程直扫 < 50 ms → 注册表离线兜底 → 并发 `adb devices -l` + 按需端口探测 → 运行期 LD 增强 PID 解析不落盘）与手动配置保护。
  - `Haa.Core.Runner`：`TaskRunner`（Link Start 秒级预检、显式连接超时无锁死锁、Python Agent 进程生命周期与 `LogCompactor` 日志精简合并）、`PostActionPolicy`、`DebugCleanupService`。
  - `Haa.Core.Update`：`UpdateService`、`PendingUpdateStore`、`PackageIntegrity`（兼容 NativeAOT 单文件更新器）。
- **`src/agent/` 定向提速**：
  - `src/agent/utils/logger.py` 以标准库 `logging` + 按天轮转处理器替换 `loguru(enqueue=True)`，模块导入耗时从 **679.4 ms 降至 < 1 ms**；`requirements.txt` 移除 `loguru`/`colorama`/`win32_setctime`/`StrEnum`。
  - `src/agent/utils/data_io.py` 修复启动期读取可选静态索引（`ui.json`/`characters.json`/`ar.json`）触发的 10 条无意义 `ERROR` 报错，降级为 `DEBUG` 并缓存。
- **Stage 2 验收结果**：
  - `dotnet build HAA.sln -c Release`：0 警告 / 0 错误
  - `Haa.Core.Tests`：**23/23 passed**（含真实 `MaaFramework v6.0.0` 资源加载 + 真实 `src/agent/main.py` TCP 握手烟测，0 启动 ERROR）
  - `tests/agent`：**239/239 OK**

## Stage 3：从零重写 MAA 风格 `Haa.Wpf`（已完成）

- **纯现代原生 MVVM（零 `Stylet` / 零 `CalcBinding` / 纯 `net10.0-windows`）**：
  - 去除 `net10.0-windows10.0.17763.0`（立省 ~22.5 MB `Microsoft.Windows.SDK.NET.dll`），仅保留 `HandyControls 3.7.0` + `gong-wpf-dragdrop 4.0.0`。
  - `src/Haa.Wpf/Infrastructure/` 实现 `ObservableObject`、`RelayCommand`/`AsyncRelayCommand`、`IUiDispatcher`（`WpfDispatcher`/`ImmediateDispatcher`）、标准 WPF 转换器、`IDialogService` 与原生 `RenameDialog`。
- **5 类旧版缺陷全部根治并写入回归测试**：
  1. 选项分支切换采用 UI 线程 `DispatcherPriority.Normal` 就地差异更新（保留父 `OptionFieldViewModel` 实例不撕毁 `ComboBox` 视觉树），`--smoke-ui` 严禁吞异常。
  2. 全局唯一 `ConnectionViewModel` 共享于「启动游戏齿轮面板」「设置 → 连接设置」「小工具 → 截图测试」，手动输入受保护、非 `adb` 文件名弹确认、设备下拉与地址输入分离。
  3. 启动零 Python / 零阻塞网络 / 延迟加载次级标签页，完整性检查与更新检查延后至窗口渲染后异步执行。
  4. `Link Start!` 秒级预检失败立即标红横幅+日志并保证复位空闲态。
  5. 设置页左栏点击滚动 + 实时搜索高亮 + 高级设置开关；虚拟化 $O(1)$ 精简合并/卡片日志；`+` 使用原生 `ContextMenu`。
- **Stage 3 验收与实机截图验证**：
  - `dotnet build HAA.sln -c Release`：0 警告 / 0 错误
  - `Haa.Core.Tests`：**23/23 passed**
  - `Haa.Wpf.Tests`：**8/8 passed**
  - 真实 `HAA.exe --smoke-ui --capture-ui`：退出码 0、`UNHANDLED_EXCEPTIONS=0`，全部 6 张实时界面截图（启动连接 / 体力作战 Schema 表单 / 完成后动作 / 自动战斗预设 / 小工具 / 设置页）已人工目视核验并修复面板重叠与齿轮图标细节。

## Stage 4：清理旧 `MAH-UI` / `HAA-WPF`、瘦身打包与全量门禁验证（已完成）

- **遗留彻底清理**：
  - 删除 `MAH-UI/`、`HAA-WPF/`、`HAA-WPF.Tests/`、`MAH-GUI-Preview/`。
  - 按 MAA 风格精简全量 UI 文案（去除 Emoji、去除 `·`/项目符号、去除冗余小字与说明、自动战斗页默认不展示原始 JSON）。
- **轻量化打包与资源优化（纯 Python 3.12 标准库 `tools/haa_build.py`）**：
  - `assets/icon.png`：**5,856.5 KB → 107.0 KB**（-98.2%）；`assets/resource/base/image/{ar,character}` 4,272 张模板无损转为 24-bit RGB PNG（**101.55 MB → 90.28 MB**），跑完 239 项 `tests/agent` 全绿。
  - `Haa.Wpf` 采用压缩单文件自包含发布（纯 `net10.0-windows`，无 `Microsoft.Windows.SDK.NET.dll`，仅含 4 语言卫星资源）。
  - `Haa.Updater` 单文件裁剪压缩发布（`updater/HAA.Updater.exe` **10.75 MB / 1 文件**，原 76.9 MB / 191 文件；若构建机具备 MSVC 链接器可加 `--aot` 启用 NativeAOT）。
  - 唯一共享份 `MaaFramework` 原生 DLL 置于发行根（`MAAFW_BINARY_PATH` 共享给 Python Agent，剔除未使用的 Win32/iOS/Gamepad/Replay/Record 控制单元及 `dxcompiler`/`dxil`/`minicap`）。
  - 精简 Embeddable CPython 3.12（`python312.zip` + `python312._pth` + 仅保留 `maa`/`strenum`/`numpy`/`hanzidentifier`/`zhon` 并预编译 `.pyc`，零 Qt/pytest/pip/PIL/wmi/cryptography/loguru）。
  - 按需同步 4 服 OCR 模型至 `assets/resource/*/model/ocr/`，不再打包 262.5 MB 的 `MaaCommonAssets` 源码库。
- **Stage 4 实测验收数据**：
  - **发行包体积**：解压 **330.59 MB**（原 683–716 MB，**-53.8%**）、文件数 **4,929**（原 13,944，**-64.7%**）、ZIP **241.48 MB**（原 339.6 MB，**-28.9%**；其中所有宿主/运行时/MaaFramework/Python/更新器合计压缩仅 ~104 MB，其余 ~137 MB 为无损游戏素材与 4 服 OCR 模型）。
  - **隔离 `%TEMP%` 实测启动**：`T_LOAD=34 ms`、`T_VM=67 ms`、`T_WIN=488 ms`、`STARTUP_MS=1,687 ms`（原 4,540–7,590 ms），`UNHANDLED_EXCEPTIONS=0`，零启动 ERROR，全部 6 张最终截图已目视核验。
  - **全量回归门禁**：
    - `dotnet build HAA.sln -c Release`：0 警告 / 0 错误
    - `Haa.Core.Tests`：**23/23 passed**（含真实 `MaaFramework v6.0.0` + `src/agent/main.py` 握手）
    - `Haa.Wpf.Tests`：**8/8 passed**
    - `tests/agent`：**239/239 OK**
    - `tests/Haa.Updater.Tests`：**20/20 OK**
    - `tests/tools`：**7/7 OK**
    - `tools/verify_portable.py`：**PASS**（零禁用资产、100% `filelist.txt` 完整、隔离启动与 Embeddable Python 共享 DLL 全部通过）
    - `tools/pending_update_probe.py`：**PASS**（OTA 与 FULL 完整更新、用户配置与状态保留）

## Stage 5：实机验证与 MAA 风格界面精细化迭代（已完成）

- **实机运行问题根治**：
  - **可选空输入校验修复**（`OptionCompiler.IsInputValueValid` + `OptionInputItemViewModel`）：`interface.json` 中默认值为空串 `""` 的可选项（如 `select_team`、`select_formation`、`select_combat_list`、`select_support_notlist_basic_info`、`A`/`B`）允许留空编译并通过校验，不再触发「地城作战/体力作战」空值格式错误；非空输入及非空默认值字段仍严格执行 `verify` 正则校验。
  - **手动停止按钮彻底修复**（`TaskQueueViewModel.LinkStartOrStopCommand` + `NativeMaaSession.RunTaskAsync` + `TaskRunner.Stop`）：将 `LinkStartOrStopCommand` 由互斥禁用 `AsyncRelayCommand` 改为始终可点击的 `RelayCommand`；取消后 `RunTaskAsync` 最长 3 秒优雅等待后收敛为 `Cancelled` 并支持二次点击强制终止 Agent 进程树与脱离 UI 线程释放句柄，确保任意异常/卡死下均可一键停机回落空闲态。
  - **步骤截图缩略图流**：`IMaaSession.TryGetCachedFrame(maxWidth: 320)` 零额外 ADB 开销读取控制器内存缓存帧并CPU 下采样为 `320×180` 缩略图，在卡片日志中展示可点击预览（受 `MaxLogThumbnails` 上限裁剪）。
- **MAA 风格 UI 与自定义能力升级**：
  - **任务队列行细节**：移除勾选框前状态圆点（沿用任务状态行底色区分运行中/成功/失败）；仅在**未执行任务且未开启隐藏开关**时鼠标悬停显示向量复制/重命名/删除图标，运行期间悬停不显示；新增右键操作提示 `ToolTip` 与底部 `[+ | 全选 | 清空/反选]` 工具条。
  - **字号体系与多控件精修**：全界面统一为 `HaaFontTitle` (`14`)、`HaaFontBody` (`12.5`)、`HaaFontCaption` (`11.5`) 三档字号；新增复用 `?` 提示徽章 `HelpBadge` 覆盖连接与全部 Schema 选项；连接配置下拉与可编辑历史地址内置删除按钮；修复深色模式下 `TabItem` 选中样式与 `Expander` 标题裁切。
  - **丰富设置与动效**：补全 `HaaStyles` 与 `TransitionHelper`（支持原速/快速/关闭过渡动效、平滑滚动、浅色/深色/与系统同步主题、自定义背景图与透明度/模糊半径/填充模式、标题栏字段开关、卡片日志缩略图上限与时间格式、运行阻止休眠、日志压缩包导出与打开日志目录）。
- **实机验收与全量测试**：
  - 实机直连在线雷电模拟器 `emulator-5554`（`LDPlayer9`, PID=9964）：实时截屏 `1280×720` 成功、「地城作战/体力作战」空参数编译 0 错误、真实 Python Agent + MaaFramework v6 触发步骤截图产出并在中途 `Stop()` 2.1s 内干净停机回归空闲态。
  - `Haa.Core.Tests`：**23/23 passed**；`Haa.Wpf.Tests`：**10/10 passed**；`tests/agent`：**239/239 OK**；`tests/Haa.Updater.Tests`：**20/20 OK**；`tests/tools`：**7/7 OK**；`verify_portable.py --capture-ui` 全部 9 张（含浅色/深色/选项/设置页）目视核验通过、`UNHANDLED_EXCEPTIONS=0`。

## Stage 6：实机二轮排查与布局 / 渲染 / 稳定性闭环修复（已完成）

- **运行时与编译稳定性修复**：
  - **日志虚拟化崩溃根治**（`TaskQueueViewModel.OnRunnerLogEmitted` + `TaskQueueView.xaml.cs` + `TaskQueueView.xaml`）：运行线程日志改由无锁批队列在 `DispatcherPriority.Background` 异步合批刷入 UI，容器滚动 `ScrollIntoView` 延后至布局空闲触发，并将 `TaskListBox` / `LogListBox` 设为 `VirtualizationMode="Standard"`，彻底消除切换「精简」「卡片」时的 `ItemsControl 衰减项目来源不一致` 异常。
  - **按 `Entry` 编译与必填自定义关卡校验**（`OptionCompiler` + `TaskRunner`）：任务参数编译优先按 `Entry`（回退 `Name`）匹配模板，修复重命名或复制「体力作战」「地城作战」后覆盖参数丢失问题；仅对 `custom_stage_*` 主关卡名字段强制非空校验，保留难度选填为空能力。
  - **异步停机解耦**：`TaskRunner.RunAsync` 的 `finally` 句柄清理限时 2.5s 后台收敛，避免设备重连未决时拖住空闲态切换。
- **界面布局、ClearType 字体与四层级视觉统一**：
  - **清空日志布局缩水根治**（`HaaStyles.HaaUnderlineTabItemStyle` + `MainWindow.xaml`）：补齐 `TabItem` 的 `HorizontalContentAlignment="Stretch"` 与 `VerticalContentAlignment="Stretch"`（修复 `TabControl` 更新内容时把 `PART_SelectedContentHost` 改回 `Left/Top` 导致退化为列宽 `MinWidth` 总和 858.4px 的根因），清空日志前后保持 100% 满屏自适应。
  - **任务行悬停零抖动**：将「复制/重命名/删除」悬停图标按钮改置于标题列右侧浮动角标内，悬停展开时不再改动表格列数或任务名排版宽度。
  - **ClearType 与统一字号**：全窗口及弹窗、`ComboBox`、`ComboBoxItem`、`TextBox`、`CheckBox`、`RadioButton`、`ToolTip`、`MenuItem` 统一启用 `Display` + `ClearType` + `UseLayoutRounding="True"`，字号规范为整数 `14 / 13 / 12`，解决下游下拉框字号偏大与文字发虚问题。
  - **问号 `HelpBadge` 说明显示**：改为代码端直接构建 `ToolTip`，绕开 WPF `Popup` 跨作用域 `ElementName` 绑定失效。
  - **四层级视觉色彩统一**（`HaaStyles.xaml` + `App.xaml.cs` + `TaskQueueView.xaml`）：建立 L0 画布 / L1 面板卡片 / L2 凹槽容器（列表底座与嵌套子选项）/ L3 独立条目的明确层级，顶部状态横幅同步适配浅色/深色主题。
- **验证门禁**：
  - `Haa.Core.Tests`：**24/24 passed**；`Haa.Wpf.Tests`：**13/13 passed**；`tests/agent`；`tests/Haa.Updater.Tests`；`tests/tools`；`tools/pending_update_probe.py` 与 `tools/verify_portable.py --capture-ui` 全部通过（含 `ClearLogs` 前后尺寸不变与零未处理异常断言），且完成实机多场景截图目视确认。
- **二轮细节精修**：
  - **表单裁切与越界修复**：移除固定 `Height="30"`/`"28"` 改为 `MinHeight="32"`/`"30"` 并为 `MiddleScrollHost` 与 `SettingsScrollViewer` 增加右侧 `14px` 滚动条留白，修复高 DPI 下 `ComboBox` 底边缺失及嵌套子项（如「使用自动编队」）被右侧滚动条压住问题；同时折叠单选框/输入框与父项同名的重复标题。
  - **固定行高与零缩放动效**：固定任务队列行悬停浮标高度为 `24px`、移除 `IsMouseOver` 透明度跳变及按钮按压缩放，确保悬停无放大/抖动。
  - **日志大图原生清晰度**：`TaskRunner.TrySnapStepThumbnail` 采集完整缓存帧，`LogItemViewModel` 在内存中以紧凑 JPEG 保留原图并按 `MaxLogThumbnails` 同步裁剪，卡片仅渲染轻量缩略图而点击弹窗展示完整原生分辨率（`HighQuality` 缩放）。
  - **小工具「实时监测」与按需问号**：将小工具「截图测试」升级为持久化连接「实时监测」（支持 `1–30 FPS` 帧率输入、原地复用 `WriteableBitmap`、实测 FPS 展示及单次截图/保存）；收紧 `HelpBadge` 显示条件，仅对易混淆或带格式规则的选项展示 `?` 提示。

## Stage 7：图形化「战斗配队」与可视化助战规则编排引擎（已完成）

- **完整资源索引与中文译名库**（`assets/index/{ui.json, characters.json, characters_lowstar.json, ar.json, character_names.json}`）：
  - 补全官方 `ui.json`（56/56 图标）、`characters.json`（292 名角色 / 787 个可用卡面图标）、`characters_lowstar.json`（42 名低星角色）与 `ar.json`（294/294 AR 卡，含全部 9 类掉落/金币/经验/工会收益 `effect` 标签），并新增 `character_names.json` 覆盖全部 334 名角色的中/日/英译名与常用别称及 19 个工会中文名。
- **Python 助战规则引擎与信息1/信息2自动切换**（`src/agent/utils/support_rules.py`、`select_support.py`、`formation.py`、`recutils.py`、`data_io.py`）：
  - 新增向后兼容的 v2 助战 `rule` 引擎：支持 5 档检索等级（`free` / `preferred` / `major` / `all` 全部 12 属性 / `custom`）、AND/OR 多条件积木（角色指定卡面或全卡面、指定 AR 或 AR 掉落效果标签、数值门槛 `Level/Skill/S.A.Lv/HP/ATK/AR_Lv/种子数值`、属性、战友偏好）、安全 AST 加权评分公式（如 `0.4 * HP + 0.6 * ATK`、`ATK + 500 * AR_Lv`）与三档兜底策略（退回最高 ATK / 最接近条件 / 报错停止）。
  - 自动根据规则引用字段规划「信息1」（`Level / Skill Lv / S.A. Lv / AR Lv`）与「信息2」（`Level / Skill/S.A.Lv / HP / ATK`）按需切换与合并解析；修复 `TraverseMatch` 传入 AR dict 参数时的兼容问题、`Formation` 对仅助战方案/自由助战的跳过校验，以及 `data_io.find_target_files` 按文件 mtime 刷新缓存并优先读取用户 `data/auto_combat/`。
- **Core 模型与分享编解码**（`src/Haa.Core/Formation/{FormationCatalog,TeamPresetModel,SupportFormulaEvaluator,TeamShareCodec}.cs`）：
  - 完整支持 6 槽位编队（前 4 出战位 + 后 2 替补位 + 支援位一键互换 + 工会 + 保留原 `fight` 走位脚本）、C# 安全公式实时校验与样本分预览、以及 `HAA-TEAM-v1:` GZip+Base64Url 紧凑分享码和 `.json` 文件双向导入导出。
- **可视化「战斗配队」界面与作战联动**（`MainWindow.xaml`、`CopilotView.xaml`、`CopilotViewModel.cs`、`CardPickerDialog`、`TeamShareImportDialog`、`TaskQueueView`）：
  - 顶部页签「自动战斗」升级为「战斗配队」：6 槽位实图头像编队板（含下方 AR 卡槽、支援位锁定提示、一键设助战位）、可视化角色/AR 选卡弹窗（中/日/英实时检索 + 属性/稀有度/AR 收益筛选）、图形化助战条件积木编排器与一键场景模板（自由最高 ATK / 自由最高等级 / 借平将门 / HP+ATK 加权 / 角色+掉落 AR）。
  - 「地城作战」与「体力作战」任务配置顶栏新增「战斗配队方案」下拉框，高级 JSON 文件输入框同步升级为预设下拉选单，保存/删除/导入配队后实时联动刷新。
- **验证门禁**：
  - `Haa.Core.Tests`：**28/28 passed**；`Haa.Wpf.Tests`：**14/14 passed**；`tests/agent`：**244/244 OK**；`tests/Haa.Updater.Tests`：**20/20 OK**；`tests/tools`：**7/7 OK**；`pending_update_probe.py` **PASS**；`verify_portable.py --capture-ui` **PASS**（4,935 文件 / 331.0 MB / ZIP 241.62 MB / `UNHANDLED_EXCEPTIONS=0`），并完成 `05_copilot.png`、`02_task_queue_dungeon.png`、`03_task_queue_combat.png` 目视核验。

## Stage 8：全局界面去冗余重构、MAA 风格统一助战规则条目与选卡 100x 性能优化（已完成）

- **全局文案、分隔符与字号规范统一**：
  - 全仓清理所有 `·`、`●`、`①②③`、`→` 与冗余提示小字（如 `● 未保存`、被动载入提示、槽位 `队长 #1 / 替补 #5 / 助战位 #4`、`点击选择角色 / 未配置 / 可选 / 从战友路人借取` 等），分隔符统一为 `/`；槽位空白态简洁呈现 `角色` / `助战` / `AR`，仅在真正需要说明的位置保留 `?` 问号提示。
  - 全量 XAML（含 `CopilotView`、`CardPickerDialog`、`TeamShareImportDialog`）严格统一至 `HaaFontTitle` (`14`) / `HaaFontBody` (`13`) / `HaaFontCaption` (`12`) 三档整数 ClearType 字号，零硬编码字号残留。
- **全局 Hover 态统一（禁止悬停线框）**：
  - 在 `HaaStyles.xaml` 与 `App.xaml.cs` 新增浅色/深色主题感知 `HaaHoverSurfaceBrush` 与扁平标签样式 `HaaChipToggleStyle`，将 `HaaSubtleButtonStyle`、`TaskQueueView` 任务行/完成后行、`CopilotView` 头像/AR/规则条目以及 `CardPickerDialog` 卡片瓦片的 `IsMouseOver` 全部改为柔和背景填充态，彻底移除悬停高亮边框线框。
- **MAA 风格统一助战规则条目与 `是/且/或/非` 逻辑扩展**：
  - `TeamPresetModel.cs` 与 `src/agent/utils/support_rules.py` 新增逐条目 `logic`（`is` / `and` / `or` / `not`）支持（兼容旧版 `match_logic` JSON，且 `not` 负向条件自动排除出属性页签规划与旧顶层键回填）。
  - `CopilotView.xaml` 与 `CopilotViewModel.cs` 重构为 MAA 风格多条目选单：移除杂乱的 ①②③ 嵌套框、快捷模板按钮堆、6 个分项按钮、空白段说明与底部摘要条；点击 `+ 新建条目` 可在同一列表内统一编排筛选条件（`是 / 且 / 或 / 非` + `角色 / AR / AR效果 / 属性 / 数值 / 战友`）与执行条件（`排序 / 战友 / 兜底`）。
- **选卡检索弹窗 100x 性能优化**（`CardPickerDialog` + `BitmapHelper` + `FormationCatalog`）：
  - 以按行分块（每行 6 卡）的 `VirtualizingStackPanel`（`IsVirtualizing="True"` + `VirtualizationMode="Recycling"`）替换非虚拟化 `WrapPanel`，同屏仅实例化约 4 行可见瓦片并移除 240 张上限截断。
  - `BitmapHelper.TryGetCachedIcon` 结合 `SemaphoreSlim(4)` 后台线程池实现全异步零阻塞图标解码；`FormationCatalog` 预缓存 `SearchBlob`；搜索框增加 `75ms` 防抖与零 LINQ 分配扫描，实测千张全量卡片单次检索 `< 1 ms`。
- **验证门禁**：
  - `Haa.Core.Tests`：**28/28 passed**；`Haa.Wpf.Tests`：**15/15 passed**（新增 `CardPicker.RowVirtualizedFilterIsSubMillisecond` 性能门禁与统一逻辑条目测试）；`tests/agent`：**245/245 OK**（新增 `is/and/or/not` 逻辑单测）；`tests/Haa.Updater.Tests`：**20/20 OK**；`tests/tools`：**7/7 OK**；`pending_update_probe.py` **PASS**；`verify_portable.py --capture-ui` **PASS**（`UNHANDLED_EXCEPTIONS=0`），完成全量界面截图目视复核。

## Stage 9：助战实机崩溃根治、两行等大编队卡、令牌链式规则与 MAA 纯白无框化升级（已完成）

- **实机助战选择崩溃根治**（`src/agent/custom/action/select_support.py`）：
  - 定位 `OSError: exception: access violation reading 0xFFFFFFFFFFFFFFFF` 根因：`_run_v2_rule` 在调用 `_click_support_tab` / `_ensure_info_view` 前缓存了 `ctrl = context.tasker.controller`，而 `MaaAgentServer` 每次调用 `context.tasker.controller` 都会重建 `ControllerClient` 代理并释放旧句柄，导致后续 `ctrl.post_screencap().wait()` 解引用悬空指针。
  - 全文件引入 `_get_controller` / `_capture_image` / `_cached_image` / `_post_click` 按需现取封装，彻底清除跨调用缓存的 `ctrl` 引用。
- **数字检索等级 `1~12` 与严格格式校验的作战动作脚本编辑器**：
  - `support_rules.py` 与 `TeamPresetModel.cs` 将 `search_level` 升级为 `1~12` 数字等级（1 级仅 FREE，N 级检索前 N 个属性页签，最高 12 级全属性，向后兼容旧字符串预设）。
  - 新增 `src/Haa.Core/Formation/FightActionValidator.cs` 严格校验原版作战 `fight` 节点（仅允许 `pos` 1~4 坐标与 `action` 步序/`loop` + `char`/`U,D,L,R,S` 方向数组），在「战斗配队」中通过「高级」开关提供实时校验与模板/格式化支持，不合规代码禁止保存与分享。
- **两行等大方形编队卡 & 令牌链式助战规则 & 独立多候选择优**：
  - `CopilotView.xaml` 取消大卡套小卡布局，改为两行等大 `84×84` 方形卡片（上行角色、下行 AR，空白显示 `+` 换行 `角色`/`AR`，下方各自独立展示名称）。
  - 助战规则改为令牌链式多条目：新建条目默认 3 个并排下拉选框（最右侧 `+` 追加选框），选单统一包含 `是 / 否 / 非 / 或 / 且 / 角色 / AR / AR效果 / 属性 / ATK / HP / 等级 / 技能 / 神器 / AR等级 / 战友 / 比较符 / 数值`；选择 `角色` 或 `AR` 弹出选卡窗口并在下拉框内直接内嵌小尺寸头像。
  - 移除列表中的排序/兜底条目，在助战规则下方独立提供「当有多个助战满足要求时」（支持最高 ATK / HP / 等级 / 技能 / 神器 / AR 等级 / HP+ATK / 自定义公式及 `?` 提示）。
- **MAA 纯白无框化界面与小工具 Tab 切换**：
  - 统一浅色模式背景为纯白 `#FFFFFF`（深色统一扁平深灰），去除任务列表选中橙框、任务行边框、状态横幅边框、完成后与按钮线框，仅保留下拉框与输入框表单线框；页签统一增加 Hover 填充反馈。
  - `ToolboxView.xaml` 将「实时监测」「调试清理」单选圆点切换为 `TabControl` 下划线页签切换。
- **验证门禁**：
  - `Haa.Core.Tests`：**29/29 passed**；`Haa.Wpf.Tests`：**15/15 passed**；`tests/agent`：**246/246 OK**；`tests/Haa.Updater.Tests`：**20/20 OK**；`tests/tools`：**7/7 OK**；`pending_update_probe.py` **PASS**；`verify_portable.py --capture-ui` **PASS**（4,935 文件 / 331.0 MB / ZIP 241.62 MB / `UNHANDLED_EXCEPTIONS=0`），已目视复核全部截图（同时保留用户自建 `dist/HAA/data/auto_combat/测试.json`）。

## Stage 10：Python 缩进助战规则树、战败自动撤退、纯静止无常驻 Hover 与公式变量规范化（已完成）

- **全局纯白静止态（Hover 仅在悬停可见）**：
  - `HaaStyles.xaml`、`CopilotView.xaml`、`TaskQueueView.xaml`、`CardPickerDialog.xaml`、`SettingsView.xaml`、`ToolboxView.xaml` 全面清除按钮、切换芯片、空白角色/AR 槽位、完成后行、嵌套选项块、卡片日志与选卡瓦片的常驻浅灰底色（`HaaSubtleSurfaceBrush` 改回 `Transparent` / 纯白），仅在鼠标悬停（`IsMouseOver`）或选中态展示柔和填充。
- **角色译名校对（不改动内部英文 key）**（`assets/index/character_names.json`）：
  - 修正 `horkeukamui` → `狼神神威`、`kimunkamui` → `山神神威`（保留旧音译在别称中便于双向检索），并同步校准 `snow`（雪狮）、`jinn`（仁）、`touji`（冬治）、`caitsith`（凯特西）、`leanansidhe`（凉南希）、`surtr`（史尔特）、`licht`（里希特）、`ravenarthur`（列文亚瑟）等官方译名。
- **战败弹窗自动安全撤退**（`src/agent/custom/action/auto_combat.py`）：
  - 新增 `_handle_defeat_retreat`：当 `_detect_defeat_or_exit` 识别到战败/转光石复活弹窗时，在报错终止前自动点击「撤退（将失去AP）」/放弃及后续结算返回按钮直至安全退出战败弹窗（硬性过滤并禁止点击任何含复活/转光石的按钮），仍返回 `False` 防止失败循环重进。
- **Python 缩进层级助战规则树、直接拖拽对齐、合并「数值：」输入框与「当没有助战满足要求时」**：
  - 删除冗余的「是」「且」关系符与所有行内占位文字/缩进按钮：每行默认「是」、同级对齐默认「且」且靠前优先；按住条目左右拖拽即可吸附调整 Python 缩进层级（左侧自动显示竖向对齐引导线）、上下拖拽排序；右键条目可切换「或」「非」或删除，仅已启用的「或」「非」才显示紧凑高亮标签，行尾 `×` 仅悬停出现。
  - 数值筛选将原分离的「数值」下拉框与数字输入框合二为一，合并为单个「数值：【输入数字】」一体化表单框。
  - C#（`TeamPresetModel.cs` / `SupportRuleConfig.EvaluateFilterTree`）与 Python（`support_rules.py` / `evaluate_filter_tree`）采用完全一致的缩进 AST 求值算法，消除长条件串与图形界面不一致风险；并向后兼容旧版 `logic` JSON。
  - 新增「当没有助战满足要求时」配置项（支持：按上方排序选最优 `best_score` / 选最高 ATK `highest_atk` / 选最接近条件 `best_partial` / 选首位助战 `first` / 停止并报错 `fail`）。
- **自定义评分公式纯英文缩写规范化**（`SupportFormulaEvaluator.cs`、`support_rules.py`、`CopilotView.xaml`）：
  - 禁止变量名包含 `.` 或 `_` 等特殊符号，统一规范为纯字母英文缩写：`HP` / `ATK` / `LV` / `SKL` / `SA` / `ARLV` / `SHP` / `SATK` / `SLV` / `SSKL` / `FRD`，并在公式旁 `?` 问号气泡中清晰说明（Python 运行时保留对旧 JSON 键名的向后兼容）。
- **验证门禁**：
  - `Haa.Core.Tests`：**30/30 passed**（新增 `IndentedRuleTreeEvaluatorMatchesPythonSemantics` 与纯字母缩写校验断言）；`Haa.Wpf.Tests`：**15/15 passed**；`tests/agent`：**248/248 OK**（新增缩进规则树、新兜底模式与战败安全撤退单测）；`tests/Haa.Updater.Tests`：**20/20 OK**；`tests/tools`：**7/7 OK**；`verify_portable.py --capture-ui` **PASS**（`UNHANDLED_EXCEPTIONS=0`），完成全量界面目视复核。

## Stage 11：助战切页回顶根治、自定义每日任务修复、正则助战规则与精简高信噪比日志（已完成）

- **助战切属性页签滚动条回顶与错选根治**（`src/agent/custom/action/select_support.py`）：
  - 根因：游戏内切换助战属性页签时列表滚动条位置不会自动归零；此前跨页扫描及切回胜出页签时未先回顶，导致后续属性页只扫描到底部漏扫顶部高配助战，且切回 `winner_tab` 后仍在底部而点错卡片。
  - 新增 `_swipe_support_list` / `_scroll_support_to_top` 并跨页签追踪 `scroll_depth`：切换任意属性页签或导航回 `winner_tab` 前必先回顶（连续两屏指纹稳定提前结束）再按页精准定位，相邻页兜底复核确保绝不点错。
- **「自定义每日任务」0 秒秒退修复 & 难度别名支持**（`assets/interface.json`、`src/agent/custom/action/quest_select.py`）：
  - 补齐 `choose_stage_AP` 下 `自定义每日任务` 缺失的 `pipeline_override`（`Combat.Entry → DailyRes.Entry`、`Global.AutoCombat.BacktoEntry → DailyRes.Entry`、`DailyRes.Go1 → DailyRes.Custom.Entry`）。
  - `QuestSelect` 自动将 `n1 / n2 / n3` 扩展匹配为 `（2） / (2)` 等游戏内难度括号格式。
- **助战规则极简化 + 自定义逻辑/正则引擎**（`SupportFilterExpressionEvaluator.cs`、`TeamPresetModel.cs`、`support_rules.py`、`CopilotView`）：
  - 移除界面中易产生歧义的「或 / 非 / 缩进」逻辑编排：普通模式每行均为纯粹且直白的 AND 条件；勾选「自定义」后可直接输入统一语法的逻辑与正则表达式（支持括号 `()`、`&&` / `||` / `!`、比较符、`~=` / `!~` 正则匹配及纯英文缩写字段 `CHAR / AR / AREFF / ELEM / HP / ATK / LV / SKL / SA / ARLV / SHP / SATK / SLV / SSKL / FRD`），C# 与 Python 100% 同构解析，保存前实时校验语法与正则有效性并自动规划信息1/信息2 与角色/AR 模板匹配。
- **日志区体验优化与后端 `[OK]` 等级重构**（`logger.py`、`LogCompactor.cs`、`HaaConfig.cs`、`TaskQueueView`、`SettingsView`）：
  - 修复阅读历史日志时被新日志强行拉到底部的问题：`TaskQueueView.xaml.cs` 监听内层 `ScrollViewer` 位置，仅在用户停留在底部附近时自动跟随滚动。
  - 移除日志区顶栏的「精简」「卡片」勾选框，统一收敛至「设置 → 界面与日志」，新增「精简重复日志」与「显示详细运行日志」开关；默认仅展示关键进度（`OK`）、警告（`WARN`）与错误（`ERR`）。
  - Python `logger.py` 注册真实 `OK`（level 25）等级，将选关命中、助战选定、编队完成、战斗完成/战败撤退完成、返回主页等核心节点升为 `logger.success`，启动引导与内部过程日志降为 `DEBUG`（仍完整落盘至 `debug/backend_*.log`）。
- **验证门禁**：
  - `Haa.Core.Tests`：**31/31 passed**；`Haa.Wpf.Tests`：**15/15 passed**；`tests/agent`：**249/249 OK**；`tests/Haa.Updater.Tests`：**20/20 OK**；`tests/tools`：**7/7 OK**；`verify_portable.py --capture-ui` **PASS**（`UNHANDLED_EXCEPTIONS=0`），完成新截图目视复核。








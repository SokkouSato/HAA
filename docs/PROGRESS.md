# HAA 开发进度记录

> 架构基线：方案 A —— 原生 C# WPF（`.NET 10`）同进程直调原生 `MaaFramework v6` + Embeddable Python 仅作为自定义 Agent。
> 历史详细阶段记录（Stage 1–11）已归档至 [`docs/PROGRESS-legacy.md`](./PROGRESS-legacy.md)。

## 已完成核心基线（Stage 1–11 摘要）

- **架构与打包**：`HAA.sln` 四项目结构（`Haa.Core` 零 WPF 依赖 / `Haa.Wpf` 纯现代 MVVM / `Haa.Updater` 单文件更新器 / `src/agent` 轻量 Python Agent）。纯标准库 `tools/haa_build.py` 打包为 win-x64 绿色版（约 `331 MB` 解压 / `242 MB` ZIP，零 Qt/pip/PIL/loguru），`tools/verify_portable.py` 覆盖包审计、隔离启动与 UI 截图验证。
- **MAA 风格纯白无框界面**：浅色统一 `#FFFFFF` 纯白背景（深色扁平深灰），严格 `14 / 13 / 12` ClearType 整数三档字号，仅表单输入框/下拉框保留线框、悬停态仅在 `IsMouseOver` 显示柔和填充，去除 `·`/Emoji/冗余说明，按需使用 `?` `HelpBadge`。
- **核心自动化与连接**：全局唯一 `ConnectionViewModel`（四阶段模拟器发现 + 手动配置保护 + 运行期 LD 增强）；`TaskRunner` 支持秒级预检、随时停机/强制终止、`[OK]`/`[WARN]`/`[ERR]` 高信噪比虚拟化卡片日志（智能粘底滚动 + 高清大图预览）；小工具提供 `1–30 FPS` 持久化实时监测与调试清理。
- **可视化「战斗配队」与助战引擎**：
  - 6 槽位两行等大方形卡片编队（含 AR 槽位、支援位互换、工会、严校验 `fight` 作战脚本编辑、`.json` 与 `HAA-TEAM-v1:` 分享码导入导出），100x 性能虚拟化异步选卡检索（完整 334 名角色官方中文译名 + 294 张 AR 收益标签）。
  - 助战规则支持数字检索等级 `1~12`、信息1/信息2 自动按需切换、普通 AND 条目与「自定义」逻辑/正则表达式引擎（C#/Python 同构）、纯英文缩写加权排序公式、5 种兜底策略；跨属性页签切换自动回顶防错选；战败弹窗自动安全撤退（禁止点击复活/转光石）。
  - 关键限制：`MaaFramework v6` 官方仅发布 64 位原生库（`win-x64`/`win-arm64`），无 32 位 Windows 原生版，但 64 位 `HAA.exe` 已通过 ADB 完整支持 32 位安卓模拟器。

---

## Stage 12：作战设置去重、Python 自动战斗入口、快速筛选覆写、助战选定识别与 Toast 通知（已完成）

- **「体力作战」与「地城作战」设置去重 & Python Agent 自动战斗保留**（`TaskQueueViewModel.cs`、`TaskQueueView.xaml`、`OptionCompiler.cs`、`interface.json`、`interface_zh.json`）：
  - 隐藏已被顶部「战斗配队方案」取代的冗余旧项（`json_load` / `select_json` / `select_support` / `select_formation` / `select_combat_list` 等），两项作战界面保持完全一致的精简结构；当当前任务无隐藏高级项时自动隐藏底部「显示高级设置」栏。
  - 新增「自动战斗」下拉选单（默认 `跟随配队方案`：若方案含 `fight` 脚本则由 MAH Python Agent `AutoCombat` 执行，无脚本则开启官方自动作战；同时支持 `仅官方自动作战` 或单独指定含脚本的 JSON），在 `OptionCompiler.CompileTaskOverride` 中干净覆写 `Global.AutoCombat`。
  - 保留并前置「快速筛选」开关（`select_support_fast`，默认关闭），问号说明：`此设置仅会覆盖 JSON 的筛选等级，只看第一页 FREE 属性。`
- **「快速筛选」实机规则覆写 & 「翻页」改名「每页下滑次数」**（`select_support.py`、`info_share.py`、`support_rules.py`、`TeamPresetModel.cs`、`CopilotView`）：
  - `_run_v2_rule` 接入 `session.select_support_fast`：开启时仅覆写检索页签为 `["default"]`（FREE）且不向下翻页（只看第一页），其余筛选条件与排序规则不变。
  - 「战斗配队」中 `翻页` 更名为 `每页下滑次数`（`SwipesPerTab`，范围 `0~10`，`0` 表示仅扫描首屏，内部兼容映射至 `max_pages_per_tab = SwipesPerTab + 1`）。
- **最终选定助战卡片识别与 `[OK]` 日志排版优化**（`tools/build_avatar_index.py`、`assets/index/avatar_descriptors.npz`、`src/agent/utils/avatar_identifier.py`、`select_support.py`）：
  - 预计算全量 3,496 张角色头像 + 294 张 AR 图标的 `2×2` 空间 BGR 颜色直方图索引（压缩仅 `660 KB`，运行期纯 `numpy` 零 `PIL`/`cv2` 依赖）。
  - 点击助战前仅对胜出的单张卡片执行两阶段识别（NumPy 粗筛 `< 6 ms` → MaaFramework 原生 C++ `UtilsFeatureMatch` 精核），自动解析官方中文角色名与 AR 名称。
  - 优化 `[OK]` / `[WARN]` 日志为清晰两行排版（如 `已选助战：平将门 #02（木 / 第2页）` + `Lv.82 / HP 10097 / ATK 8153（评分 8930.6 / 命中 28/44）`），去除 `任意(-)`、`AR=-`、`AR_Lv=0` 等冗余字段。
- **任务完成通知升级为 Toast**（`WindowsToastHelper.cs`、`IDialogService.cs`、`MainWindow.xaml(.cs)`、`TaskQueueViewModel.cs`）：
  - 全部任务执行成功时不再在日志区顶部显示绿色横幅，改为同时触发 **Windows 系统原生 Toast**（Win32 `Shell_NotifyIconW` 兼容绿色便携版并自动清理临时图标）与 **应用内右下角悬浮 Toast**（5 秒自动消失，支持手动关闭）。
- **验证门禁**：
  - `Haa.Core.Tests`：**31/31 passed**；`Haa.Wpf.Tests`：**16/16 passed**；`tests/agent`：**250/250 OK**；`tests/tools`：**7/7 OK**。
  - `tools/haa_build.py build` + `tools/verify_portable.py --capture-ui`：**PASS**（4,938 文件 / 331.75 MB / ZIP 242.31 MB / `UNHANDLED_EXCEPTIONS=0`），已用内置 Python 实测加载 3,496 角色 / 294 AR 特征索引并目视复核 `02_task_queue_dungeon.png`、`03_task_queue_combat.png`、`05_copilot.png`；用户自建配队与配置已完整保留在 `dist/HAA/`。

---

## Stage 13：战斗配队可折叠布局、小工具精简、MAA 上游多模拟器/增强/触控/定时执行与设置界面统一对齐（已完成）

- **「战斗配队」三段可折叠结构与新默认值**（`CopilotView.xaml`、`CopilotViewModel.cs`、`TeamPresetModel.cs`）：
  - 移除顶栏「高级」「JSON」勾选框，重构为三段 MAA 扁平可折叠 `Expander`：**「配队配置」**（默认展开、可折叠）、**「助战规则」**（默认折叠、点击展开）、**「高级设置」**（置于助战规则下方、默认折叠，内含「作战动作」与「JSON 预览」）。
  - 新建配队默认 **检索等级 = `3`**、**每页下滑次数 = `4`**（`MaxPagesPerTab = 5`）。
- **「小工具」精简**（`ToolboxView.xaml`、`ToolboxViewModel.cs`）：
  - 移除工具栏冗余的「自动检测」按钮，按钮精简为 `帧率` / `开始监测(停止)` / `截图` / `保存`，状态文案精简为 `1280×720 / 10.0 FPS`，并补齐「调试清理」标签的 `HaaFontBody` 字号统一。
- **MAA 上游多模拟器、增强模式、触控模式与 GPU 推理支持**（`HaaConfig.cs`、`MaaNative.cs`、`IMaaSession.cs`、`NativeMaaSession.cs`、`EmulatorDiscovery.cs`、`TaskRunner.cs`、`ConnectionViewModel.cs`）：
  - 连接配置扩展覆盖 MAA 上游主流模拟器：`自动识别` / `雷电模拟器` / `MuMu 模拟器 12` / `蓝叠模拟器 (BlueStacks)` / `夜神模拟器` / `逍遥模拟器` / `AVD / ModAVD` / `Androws` / `WSA / 通用 ADB`（补齐 Nox / MEmu / WSA / AVD 进程与注册表发现及 MuMu 12 安装目录/实例序号推导）。
  - 基于 `MaaAdbControlUnit.dll`（MaaFramework v6.0.0）原生支持全部 5 种增强模式：`extras.ld`（雷电 9/14）、`extras.mumu`（MuMu 12 截图 + IPC 触控）、`extras.avd`、`extras.modavd`、`extras.androws`。
  - 新增「触控模式」选择：`自动 (推荐)` / `MiniTouch` / `MaaTouch` / `ADB Shell` / `增强触控 (MuMu 12 / ModAVD / Androws)`，直连 `MaaAdbInputMethods` 位掩码；新增连接失败重启 ADB Server / 自动拉起模拟器重试、退出时结束 ADB 进程、以及连接设置内嵌「截图测试」（输出 `min/avg/max ms`）。
  - 性能设置新增 MaaFramework v6 原生「推理后端」切换：`自动 (推荐)` / `DirectML (GPU)` / `WebGPU` / `CPU`（`MaaResourceSetOption`）。
- **MAA 风格「定时执行」、任务常规/高级底栏 Tab 与设置页全局对齐/字号统一**（`ScheduledTaskService.cs`、`SettingsViewModel.cs`、`MainViewModel.cs`、`SettingsView.xaml`、`TaskQueueView.xaml`、`HaaStyles.xaml`）：
  - 新增 `ScheduledTaskService` 与「定时执行」设置卡片：支持 8 组每日定时（`定时 1~8`）、每槽独立配置方案、强制定时启动、启动前显示窗口、定时前系统 Toast 通知及 Windows 计划任务唤醒同步。
  - 补全 MAA 风格启动/运行设置：开机自动启动 HAA（`HKCU Run`）、启动后自动开启模拟器、模拟器启动测试与附加命令、开始前/结束后脚本、手动停止启用脚本、限制单次运行时长、托盘开关。
  - 任务队列中间栏底部改为 MAA 风格 `[ 常规设置 | 高级设置 ]` 双段切换 Tab；全量 XAML 通过三档 ClearType 字号（`14 / 13 / 12`）逐项核查，`SettingsView` 全面引入 MAA 分级带标题水平分割线（`HaaLabeledDividerStyle`）并统一列宽对齐。
- **验证门禁**：
  - `dotnet build HAA.sln -c Release`：0 警告 / 0 错误；`Haa.Core.Tests`：**33/33 passed**；`Haa.Wpf.Tests`：**17/17 passed**。
  - `tools/haa_build.py build` + `tools/verify_portable.py --capture-ui`：**PASS**（4,938 文件 / 331.77 MB / ZIP 242.32 MB / `UNHANDLED_EXCEPTIONS=0`），已目视复核 `05_copilot.png`、`06_toolbox.png`、`07_settings_light.png`、`09_settings_ui_update.png`；用户自建配队与配置已完整保留。

---

## Stage 14：应用图标、系统托盘、自定义主题色、MAA 风格更新公告与设置交互修复（已完成）

- **项目图标（戌孝 5★ 英雄/射击）与左对齐标题栏**（`src/Haa.Wpf/Assets/haa.ico`、`haa.png`、`assets/icon.png`、`Haa.Wpf.csproj`、`MainWindow.xaml`）：
  - 基于 `character/moritaka/04/default/icon_moritaka04.png` 生成 7 档分辨率（16–256px）圆角多帧 `.ico` 与 256px `.png`，配置 `<ApplicationIcon>`、窗口 `Icon` 与系统托盘图标；标题栏改为紧贴原生图标的左对齐布局。
- **常驻系统托盘与最小化至托盘**（`TrayIconService.cs`、`WindowsToastHelper.cs`、`MainWindow.xaml.cs`、`MainViewModel.cs`、`SettingsViewModel.cs`）：
  - 基于 Win32 `Shell_NotifyIconW` + `HwndSource` 消息钩子实现完整常驻托盘：支持「显示托盘图标」与「最小化时隐藏至托盘」实时生效、左键单击/双击还原窗口、右键主题化菜单（显示主窗口 / Link Start 或停止 / 退出 HAA）、`TaskbarCreated` 探索器重启自恢复，并与系统 Toast 通知共享托盘通道避免图标重复或误删。
- **修复设置滚动跳顶、蓝框选中、顶部 Tab 常驻悬浮态与虚线焦点框**（`SettingsView.xaml(.cs)`、`TransitionHelper.cs`、`HaaStyles.xaml`、`CopilotView.xaml`、`TaskQueueView.xaml`、`CardPickerDialog.xaml`）：
  - 拦截 `SettingsScrollViewer` 内容区聚焦引发的 `RequestBringIntoView` 并给测试按钮设置 `Focusable="False"`，根治点击「测试连接」「截图测试」禁用焦点按钮时页面自动跳回顶部的问题。
  - 顶部 `HaaUnderlineTabItemStyle` 悬浮触发器改为 `SourceName="TabBg"`，解决鼠标位于页面内容区时仍误触发 Tab 标题悬浮底色的问题。
  - 重写设置左侧分类 `ListBoxItem` 与底部「高级设置」`ToggleButton` 模板，彻底移除 Windows Aero 蓝色选中框与线框；全局控件及内联卡片按钮模板统一 `FocusVisualStyle="{x:Null}"`，消除点击卡片/复选框后的虚线焦点框。
- **可自定义主题色**（`HaaConfig.cs`、`App.xaml.cs`、`SettingsViewModel.cs`、`SettingsView.xaml`）：
  - 在「设置 / 界面设置」新增 8 组精选预设色板 + 自定义十六进制色值输入（实时同步派生 `HaaAccentBrush`、`HaaAccentHoverBrush`、`HaaAccentSoftBrush`、`PrimaryBrush`、`DarkPrimaryBrush` 并适配浅色/深色主题）。
- **MAA 风格更新公告系统**（`assets/announcement.md`、`AnnouncementDocument.cs`、`AnnouncementWindow.xaml(.cs)`、`IDialogService.cs`、`MainViewModel.cs`、`tools/haa_build.py`）：
  - 新增 `assets/announcement.md` 模板（按 `### ` 自动拆分为左侧导航分段与 `NEW` 标签），基于 `版本号:内容SHA256` 在每次更新后首次启动自动弹出；必须滑动阅读至底部方可解锁勾选「下次更新前不再显示」并点击确认；同时在「设置 / 关于」提供「查看公告」随时回看入口。
- **验证门禁**：
  - `dotnet build HAA.sln -c Release`：0 警告 / 0 错误；`Haa.Core.Tests`：**34/34 passed**；`Haa.Wpf.Tests`：**18/18 passed**。
  - `tools/haa_build.py build` + `tools/verify_portable.py --capture-ui`：**PASS**（4,939 文件 / 332.47 MB / ZIP 243.02 MB / `UNHANDLED_EXCEPTIONS=0`），目视验收 `01_task_queue_startup.png`、`07_settings_light.png`、`08_settings_dark.png`、`09_settings_ui_update.png`、`09b_settings_custom_accent.png`、`11_announcement.png`；用户配置与自定义配队已恢复至 `dist/HAA/`。

---

## Stage 15：编队缺角色报错修复、MAA 标题栏/公告/Toast 精修、配队页交互优化与 GitHub 仓库发布（已完成）

- **修复未拥有角色编队假成功 Bug**（`assets/resource/base/pipeline/combat/global_combat.json`、`src/agent/custom/action/formation.py`、`select_support.py`）：
  - 移除 `Global.AutoCombat.Formation` 与 `Global.AutoCombat.SelectSupport` 上掩盖错误的 `"on_error": ["Global.GoBackToHomePage"]` 恢复边；改为由 `Formation.run` / `SelectSupport.run` 在返回 `False` 前自行安全退回主页，从而既避免后续任务卡在弹窗、又确保 MaaFramework 明确标记该任务为 **失败（`[ERR]`）**，并补充缺失角色/AR 中文告警日志与配队页「请务必确保选择的角色已拥有，否则战斗将出错」提示。
- **战斗配队页无分割线与高级设置单栏化**（`CopilotView.xaml(.cs)`、`CopilotViewModel.cs`）：
  - 去除三个折叠面板与 hover 冲突的底部分割线；将「高级设置」内堆叠的两个 JSON 输入框合并为 `[ 作战动作 | JSON 预览 ]` 单栏分段切换，展开时自动平滑滚动定位，并优化滚轮事件穿透防止页面滚动卡在文本框内。
- **MAA 风格公告严格滚底与红点消除**（`assets/announcement.md`、`AnnouncementWindow.xaml(.cs)`）：
  - 按 MAA 精简模板重写公告内容，支持 `#### ` 小标题与悬停显示 URL 的蓝色可点击超链接；左侧改为 MAA 红色未读圆点，点击查看或读完后立即消失；修复首帧布局前误解锁问题，未滑动至底部前同时锁定勾选框与「确认」按钮。
- **MAA 标题栏格式与右上角细长 Toast 通知全覆盖**（`Haa.Core.csproj`、`HaaCoreInfo.cs`、`MainViewModel.cs`、`MainWindow.xaml(.cs)`、`IDialogService.cs`、各 ViewModel）：
  - 构建时自动嵌入 Git 短哈希，标题栏按 `HAA (配置名) - 版本#commit - 资源版本#commit - 模拟器 (地址) - 服务器` 格式显示，有更新时在标题前展示彩色渐变「检测到更新」快捷按钮。
  - Toast 统一移至右上角并采用带戌孝头像与时间戳的 MAA 细长卡片样式，广泛接入保存/删除/导入配队、复制日志/JSON、连接与截图测试、主题色切换、日志导出与调试清理等高频操作。
- **精简 `README.md` 与 GitHub 仓库发布**：
  - 参照 MAA 编写精简版 `README.md`，通过 `.gitignore` 清理冗余旧目录与未使用的 165 MB 服务端 OCR 模型，使用 `gh` CLI 新建 `SokkouSato/HAA` 仓库并推送干净的 `Initial commit`。
- **验证门禁**：
  - `Haa.Core.Tests`：**34/34 passed**；`Haa.Wpf.Tests`：**18/18 passed**；`tests/agent` 相关回归（43/43 passed）；便携版打包校验 `UNHANDLED_EXCEPTIONS=0`，目视验收 `01_task_queue_startup.png`、`05_copilot.png`、`05b_copilot_advanced.png`、`11_announcement.png`。

---

## Stage 16：体力不足报错退出、移除日志横幅、分级 Toast、软件/资源分离 GitHub 更新、GPL-3.0 协议与 Release v2.0.0 发布（已完成）

- **体力不足不再假成功**（`global_combat.json`、`combat_drink.py`）：
  - 移除 `Global.AutoCombat.PreDrink` 掩盖错误的 `"on_error": ["Global.GoBackToHomePage"]`；进本前体力/DP 不足且无可用药水时记录明确 `[ERR]` 日志、自行安全退回主页并返回 `False`，由框架正确标记任务失败。
- **删除日志顶部横幅 & 分级 Toast 显示时长**（`TaskQueueView.xaml`、`TaskQueueViewModel.cs`、`IDialogService.cs`、`MainWindow.xaml.cs`）：
  - 移除日志区顶部报错/成功横幅，全面交由右上角 MAA 细长 Toast 呈现。
  - Toast 支持按等级控制时长：任务完成 / 任务失败通知持久显示直到手动关闭（`durationSeconds = 0`），校验错误 4.5s，常规保存/复制等操作 3.0s。
- **软件更新与资源更新分离（默认 GitHub Releases，支持自定义源与代理）**（`UpdateService.cs`、`HaaConfig.cs`、`SettingsViewModel.cs`、`SettingsView.xaml`、`tools/haa_build.py`）：
  - `UpdateService` 原生解析 GitHub Releases API（默认 `https://api.github.com/repos/SokkouSato/HAA/releases`）与自定义 JSON 清单，并接入 `HTTP 代理` 与 `SHA256SUMS.txt` 自动校验。
  - 拆分「软件更新」（下载完整/OTA 包经 `HAA.Updater.exe` 安装）与「资源更新」（下载 `HAA-resource-*.zip` 安全原地更新 `assets/`，无需重启且保留用户 `config/` 与 `data/`）；`tools/haa_build.py build` 同步产出软件 ZIP、资源 ZIP 与 `SHA256SUMS.txt`。
- **GPL-3.0 开源协议与 GitHub Release `v2.0.0` 发布**：
  - 仓库根目录新增标准 `LICENSE`（GNU GPL-3.0），在 `README.md` 与 `assets/announcement.md` 标注 GPL-3.0 协议及基于 MAA / MaaFramework / MAH 二次开发说明。
  - 推送代码至 `SokkouSato/HAA` 并通过 `gh release create v2.0.0` 发布首个正式 Release（附 `HAA-2.0.0-win-x64.zip`、`HAA-resource-v1.0.1.zip`、`SHA256SUMS.txt`）。
- **验证门禁**：
  - `Haa.Core.Tests`：**35/35 passed**；`Haa.Wpf.Tests`：**18/18 passed**；`tests/agent` 回归（46/46 passed）；`tools/haa_build.py build` + `tools/verify_portable.py`：**PASS**（`UNHANDLED_EXCEPTIONS=0`）。

---

## Stage 17：全槽位缺角色报错通知、助战次行 `[OK]` 等级、详细日志防跳动、内置预设清理、上游多语言/资源同步、Canary 通道与苦咖喱授权戌孝图标（已完成）

- **全槽位（含替补位 `#5`/`#6`）缺角色 `[ERR]` 报错与 Toast 通知**（`formation.py`、`recutils.py`、`avatar_identifier.py`、`TeamPresetModel.cs`、`TaskRunner.cs`）：
  - `TeamPresetModel.ToJson` 在 `SUPPORT` 写入显式 `"position"`，`formation.py` 改为按真实数字槽位映射 `dict[int, (final_pos, role_key)]`（前排留空时不再把替补位 `#5`/`#6` 错误前移），槽位标题 OCR 阈值调至 `0.75` 并支持尾部 `SUB` 槽位间距推导与最多 3 页角色盒翻页检索。
  - `TraverseMatch`（`single_target=True`）拒绝返回多命中占位框 `[0, 0, 1, 1]`，并在弱特征命中时通过 `avatar_identifier.verify_character_portrait` 校验内框角色色彩直方图，杜绝未拥有角色误命中同星级/同属性外框。
  - 任意槽位（队长位 `#1`、出战位 `#2~#4`、替补位 `#5~#6`）未找到角色时统一以官方中文名与槽位名输出 `[ERR]` 日志，安全退回主页后将具体 `[ERR]` 原因透传至右上角持久化失败 Toast 通知。
- **助战选择次行日志统一 `[OK]` 等级**（`src/agent/utils/logger.py`）：
  - `_ConsoleFormatter` 对多行消息逐行附加时间戳与级别前缀（如 `| OK    |`），确保 `Lv.80 / HP ... / ATK ... / AR ...（评分 ... / 命中 ...）` 在前端以绿色 `[OK]` 等级展示。
- **开启「显示详细运行日志」时严格保持滚动条位置**（`TaskQueueView.xaml(.cs)`、`TaskQueueViewModel.cs`）：
  - `LogListBox` 启用 `VirtualizingPanel.ScrollUnit="Pixel"`，分离程序自动滚底与用户真实滚动（鼠标滚轮上滑立即解除粘底，`ExtentHeightChange` 不误触发重粘底）。
  - 用户上滑查阅历史日志期间暂停顶层 `VisibleLogs.RemoveAt(0)` 与缩略图回收，避免高频 `INFO` 日志冲刷顶层条目导致视口漂移；回滚到底部后自动恢复 `2000` 条上限裁剪。
- **清空内置配队 JSON 预设**（`assets/data/auto_combat/`、`assets/interface.json`、`CopilotViewModel.cs`）：
  - 移除内置 `default/default.json` 与 `flower/flower.json`，清空 `interface.json` 中的 `"default.json"` 默认占位，新鲜安装保持干净空预设列表并保留用户 `data/auto_combat/` 自建方案。
- **上游 `MAH v2.1.0` / `mah_res` 最新资源与四语支持兼容导入 + 开发者专用兼容器**（`assets/`、`data_io.py`、`team_select.py`、`special_daily_reward.py`、`App.xaml.cs`、`SettingsView`、`tools/sync_upstream_mah.py`）：
  - 补齐 `quartawa/mah_res`（`圣诞玩具王国#261204`）缺失的 122 张角色模板并无损压缩，重算 `avatar_descriptors.npz`（`3,526` 角色模板 + `294` AR，`665 KB`）；合入上游字面文件名转义、`CloseTeamSelect` 选队卡死恢复、单卡 ROI 限定 AR 匹配与周年关卡独立助战配置，同时在设置中开放 `简体中文 / 繁體中文 / 日本語 / English` 四语任务配置切换。
  - 新增仅存在于开发仓库（不随便携版分发）的上游同步与兼容器 `tools/sync_upstream_mah.py`，一键拉取并自动施加 HAA 兼容补丁（版本更新至 `v1.0.2`）。
- **新增 `Canary` 更新通道与问号说明**（`UpdateService.cs`、`HaaCoreInfo.cs`、`SettingsViewModel.cs`、`SettingsView.xaml`）：
  - 更新设置新增 `正式版 (Stable)` / `公测版 (Beta)` / `金丝雀版 (Canary)` 三通道选择与 `?` `HelpBadge` 版本差异说明；`UpdateService` 实现通道分级 SemVer 比较（`canary < alpha < beta < rc < stable`）与多预发布版本择优。
- **苦咖喱授权戌孝同人头像图标与版权声明**（`assets/icon.png`、`src/Haa.Wpf/Assets/haa.png`、`haa.ico`、`.gitignore`、`LICENSE`、`README.md`、`tools/haa_build.py`）：
  - 采用画师 [苦咖喱 (@bitteracurry)](https://x.com/bitteracurry) 授权截取的戌孝圆角正方形头像生成应用图标（`.gitignore` 排除 27 MB 原图不随仓库分发），并在 `LICENSE`、`README.md` 与 `THIRD_PARTY_NOTICES.md` 明确标注图标不适用 GPL-3.0 协议，严禁二次修改、拆分、再授权或商用。
- **「选择队伍」与战斗配置顺序及 `TeamSelect` 实机识别修复**（`TaskQueueView.xaml`、`TaskQueueViewModel.cs`、`team_select.py`、`select_support.py`、`formation.py`、`global_combat.json`、`interface.json`）：
  - 将体力作战与地城作战面板的「选择队伍」移至最顶部（位于「战斗配队方案」与「自动战斗」之前），实机顺序统一为：**借助战 → 选择队伍（`TeamSelect`）→ 按配队方案上人（未选方案时自动选取默认最优助战并沿用所选队伍）**。
  - 修复 `TeamSelect` 点击「选择队伍」后未等待弹窗即识别导致把角色卡属性（`40/4` / `625` / `59`）误判为队伍编号的问题：改用弹窗就绪探测、`Team\s*\d+` 严格匹配、`UtilsSwipe` 显式坐标自适应上下滑动，并移除 `Global.AutoCombat.TeamSelect` 掩盖报错的 `on_error`。
- **验证门禁（`v2.1.0` / 资源 `v1.0.3`）**：
  - `Haa.Core.Tests`：**36/36 passed**；`Haa.Wpf.Tests`：**19/19 passed**；`tests/agent` 专项与回归全绿；`tests/tools`：**18/18 passed**；`tools/sync_upstream_mah.py --check-current`：**PASS**。

- **v2.1.1**: 助战选择修复（扫描前先回顶、重定位失败不再沿用过期坐标点击，避免选错助战）；黄金洞窟加入专用滑动/探索回退，防止卡死或误入其他地城。

- **v2.1.2**: 更新器不再要求 HAA.dll（单文件发布）；更新包按 SHA-256 本地缓存复用；黄金洞窟进入后文本不符则报错并返回主页（DungeonFail）。

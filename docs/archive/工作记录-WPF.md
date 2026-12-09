# HAA 原生 WPF 工作记录

> 负责人：WPF 子智能体 `wpf`；写入范围仅 `HAA-WPF/**` 与本文件。  
> 建立时间：2026-12-02 00:51（Asia/Taipei）；最终状态见文末“最终 WPF 集成验收”，此前旧 UI/旧协议与待验收内容均为历史排查记录。

## 本轮目标

按 MAA v6.23 实图收紧原生 WPF 主界面：顶部四标签、浅灰白工作区、黄色强调、左侧任务勾选队列及逐项齿轮参数、下方 Link Start；保留 HAA 日志精简/展开、真实桥接和便携自动定位。六个功能页面通过四个顶部标签组织，所有可见按钮必须具备真实行为。

## 已核对基线

- 已读取 `工作记录.md`、`HAA-WPF/README.md`。
- 已用 `read_image` 查看 `HAA-WPF/artifacts/maa-reference.png` 与 `HAA-WPF/artifacts/main-window.png`。
- 参考图为约 1000×750 的浅色 MAA 窗口；旧 HAA 截图仍为深蓝侧栏、蓝色强调和大面积卡片，与目标差异明显。
- 正在读取并审查未提交的 `MainWindow.xaml(.cs)`、`Themes/Controls.xaml` 及关联代码；尚未进行本轮构建或真实 RPC。

## 修改日志

- 00:51 建立本专项记录，后续关键修改、构建命令和结果持续追加。
- 01:00 用户补充两张 MAA 实图：确认自绘标题栏/窗口控制按钮，以及选中任务后齿轮左键进入任务设置。实现时保留该真实交互；协议不支持的复制、重命名、删除不制作假按钮。
- 01:06 用户再补两张设置页实图，继续采用可搜索左分类、右侧分组内容，不恢复深色侧栏。
- 01:08 按根智能体便携审查修正 `PreferencesStore.DiscoverBridgePath`：有效 `HAA_BRIDGE` 环境变量现在先于用户配置，与 README 所述优先级一致。
- 01:10 第一轮截图未更新。直接 `dotnet HAA.dll --capture-ui=... --exit-after-capture` 后获得退出码 `-1073741571`（Stack overflow）：`OnDispatcherUnhandledException` 在设置 `Handled` 前弹 MessageBox，弹窗异常递归。已改为先标记 Handled、输出原始异常到 stderr、保护弹窗调用；继续重建定位首个 UI 异常。

## 构建与截图

- 00:55 基线命令：在仓库根目录设置 `DOTNET_CLI_HOME/APPDATA/LOCALAPPDATA/NUGET_PACKAGES/TEMP/TMP` 到 `.tools`，执行 `& .\.tools\dotnet\dotnet.exe build .\HAA-WPF\Haa.Wpf.csproj -c Release`。
- 00:55 基线结果：失败，0 警告、1 错误；`MainWindow.xaml(170,34) MC3088`，`Grid.ColumnDefinitions` 位于按钮内容之后，属性元素顺序无效。该错误会在布局修正中处理。
- 代码审查另发现：`TaskStartButton` / `TaskStopButton` / `_enabledTasks` 为旧六页残留；`RefreshLogsAsync(showToast: false)` 没有对应参数；任务齿轮和多个完成后动作事件只有 XAML 声明；截图页码仍是旧六页映射。将逐项修正并重新构建。
- 01:03 第二次 Release 构建（同基线命令）：XAML MC3088 已消失；出现 6 个 C# 编译错误，分别是四页 `NavItem` 旧三参数构造残留、WPF `Thickness` 不支持双参数、`Window.ShowDialog` 多传 Owner（Owner 已设置）。已全部针对修正，继续构建。
- 待执行：修正后再次 Release 构建；如捕获入口可用，使用 `--capture-ui` 更新主窗口截图并人工复核；不启动游戏任务。

## 待实测 / 风险

- 真实 RPC 最终由根智能体统一执行。
- 模拟器连接、任务启动/停止、设备截图和实时预览仍需在有效后端与设备环境中实测。

## wpf-ui 接续

- 01:12 接替异常中断的 `wpf`：已按要求复读主记录、本记录、README、`MainWindow.xaml(.cs)`、`Themes/Controls.xaml`、`App.xaml.cs`、`PreferencesStore.cs`，并用 `read_image` 复核 MAA 参考图与旧主窗口截图。
- 已确认保留 `HAA_BRIDGE` 环境变量优先于用户配置的修正；接续范围仍仅 `HAA-WPF/**` 与本文件，不提交 Git、不启动游戏任务。
- 当前首先重跑本地 `.tools/dotnet` Release 构建，再捕获新截图并读取首个实际 UI 异常；随后核对四标签、任务参数、Link Start、完成后动作、日志与设置按钮，最后按稳定性执行开发后端 RPC 烟测。
- 01:13 接续 Release 构建通过：`.tools/dotnet/dotnet.exe build HAA-WPF/Haa.Wpf.csproj -c Release`，**0 警告、0 错误**，新产物为 `HAA-WPF/bin/Release/net10.0-windows/HAA.dll`。
- 01:14 首次接续截图仍退出 `-1073741571`，但 stderr 已抓到首个真实异常：`MainWindow.xaml` 日志 `DataTemplate` 把 `DataTrigger` 放进 `Border.Triggers`，运行时报“Triggers 集合成員的型別必須是 EventTrigger”。现移至合法的 `DataTemplate.Triggers`；异常处理器虽先 `Handled`，MessageBox 嵌套消息泵仍反复进入同一处理器，补截图模式禁弹窗与弹窗重入保护。

## lead 接管续作（2026-12-02 12:20 起，Asia/Taipei）

> 原会话在 01:14 后继续工作到 12:16（WPF 构建通过、`main-window-v3.png`、`rpc-smoke-v3.json`、`dist/HAA` 便携烟测 `ok=true`），但记录未更新且 ZIP 未生成。本次由根智能体 `lead` 直接接管 WPF 范围，写入边界不变：`HAA-WPF/**` 与本文件。

### 基线复核

- 12:25 `.\HAA-WPF\build.ps1 -Configuration Release`：**0 警告 0 错误**；系统已安装 .NET 10 Desktop Runtime 10.0.15，`bin/Release/net10.0-windows/HAA.exe` 可直接运行。
- 12:27 四页截图（home/combat/tools/settings）全部 `UI_CAPTURE` 成功，无 `HAA_UI_ERROR`。对照 `maa-reference.png` 发现：
  1. 顶部标签 `NavigationList` 右侧出现多余竖向滚动条（ListBox 默认 ScrollViewer 溢出 1–2px）。
  2. 标题重复品牌：“HAA · HAA Afterschool Assistant”。
  3. 精简日志仍显示 `Bridge` stderr 诊断（DEBUG），12/12 条全是 `[proactor]`/`Thread started` 类技术噪音。
  4. 自动战斗页 JSON 预览为空：`ApplyState` 期间 `_initializing=true` 使 `SelectionChanged` 直接返回，之后无人加载预设。
  5. 任务参数面板对真实任务几乎为空：旧实现只为顶层标量生成编辑器，而 `task_option` 顶层全部是对象/数组（`{"value":"Yes"}`、`{"挑战次数":"1"}`、`[{value,children}]`），用户只能用高级 JSON。
  6. “完成后参数”只显示原始 JSON；右侧“作战信息”文本块被日志区裁切。

### 修改

- `MainWindow.xaml`：`NavigationList` 禁用竖向滚动条；中栏改为 `*`、右栏固定 300；移除被裁切的“作战信息”块；右侧改为 MAA 式“完成后”清单（互斥 CheckBox + 高级 JSON 折叠）+“作战画面”卡片；参数面板高级 JSON 绑定 `TextChanged`。
- 新增 `MainWindow.Options.cs`（partial）：
  - **schema 驱动的任务参数表单**：按桥接 `form_schema` 渲染 `switch/select/combobox`（ComboBox）、带 `children` 的选项（缩进子表单）、`inputs/input/text`（TextBox + `verify` 正则校验，空值视为使用默认）、`show`（按 `json_path` 读取 `state_summary`）。兼容两种存储形态：目标项列表 `[{value,children}]` + `_binding_active`（新增项用 `UpsertEntry`），以及单对象 `{value,children}`（原地改写）；子项键同时识别旧格式 `{父}_child_{case}_{子项}_{序号}` 与纯子项名；后端标记 `hidden:true` 的子项不显示；`_` 开头键原样保留。
  - 草稿模型：`_draftOption`（`JsonObject`）与表单/高级 JSON 双向同步；`FormChanged` 只重绘不重置草稿；同一任务在状态刷新（`ApplyState`/`ApplyTasksResult`）时通过 `RestoreKeptDraft` 保留未保存修改；保存走 `update_task_option` 整体回传。
  - 完成后清单：`PostActionChoices`（关闭模拟器/退出 HAA/运行其他配置/运行程序/关机）互斥，全不勾即 `none`；与左上 ComboBox、高级 JSON 三向同步，勾选即保存，保存时保留 `target_config/program_path/program_args`。
- `MainWindow.xaml.cs`：标题改为 `FullTitle` + `Title="FullTitle Version"`；`AddDiagnostic` 在精简模式只进原始日志、不进视图（`UpdateLogCount` 单独维护计数）；`EnsurePresetsLoadedAsync` 在 `ApplyState` 后与切换到自动战斗页时自动加载预设；设置页“连接与后端”显示当前生效的 Python/桥接/项目；`--capture-task=<任务>` 指定截图时选中的任务；`--form-probe=<任务>` 无头验证钩子（渲染表单、把首个下拉切到第 3 项、打印 `FORM_PROBE=草稿 JSON`，不保存）。
- `Services/PreferencesStore.cs`：新增 `ResolveRuntime`——优先级改为 **`HAA_*` 环境变量 → 便携包布局（程序目录同时存在 `runtime/python/python.exe`、`MAH-UI/haa_bridge.py`、含 `interface.json` 的 `MAH-GUI-Preview` 时始终用包内运行时，不读用户配置）→ 用户配置 → 开发目录向上发现 → PATH**；便携模式不把绝对路径持久化到 `wpf-settings.json`。
- `Services/HaaBridgeClient.cs`：改用 `ResolveRuntime`，暴露 `IsPortableLayout`；子进程环境加 `PYTHONDONTWRITEBYTECODE=1`。
- `README.md`：按四标签布局、表单类型表、完成后清单、运行时定位顺序重写。

### 验证

- 13:00 五张截图（home、home+地城作战、home+体力作战、combat、settings）均成功：`main-window-home-dungeon.png` 显示 選擇關卡/挑戰次數/使用體力藥/選擇隊伍/快速選取最高ATK/從JSON文件導入 及其子项（選擇助戰角色 → 基礎信息），隐藏子项未显示；`main-window-home-reward.png` 显示 檢查週年特別任務=是 展开的 是否使用體力藥/經驗關卡設定/金幣關卡設定；`main-window-combat.png` 自动载入 `default/default.json`；精简日志视图 0 条（原始 12 条诊断）；顶部无滚动条；标题 “HAA Afterschool Assistant v1.0.1 · WPF 0.1”。
- 13:12 `--form-probe=地城作战`（真实桥接）输出草稿：`_binding_active.choose_stage_dungeon="池袋地下大迷宫"`，`choose_stage_dungeon` 新增 `{value:"池袋地下大迷宫", children:{}}`，其余键原样；`--form-probe=领取奖励` 保留 `check_special_daily` 的 `{"value":"Yes","children":{...}}` 形态。
- 13:13 `.tools/verify-logs/roundtrip_option.py`：把上述草稿经真实桥接 `update_task_option` 写入 → `get_state` 回读 `_binding_active` 与新条目一致、`_speedrun_config` 不变（**ROUNDTRIP_OK**），随后用原值恢复（**RESTORED_OK**），`MAH-GUI-Preview/config/configs/*.json` 已回到原选择。
- 发现并修复：`ApplyState` 被 `StartAsync` 的 `StateReceived` 事件与 `ConnectAsync` 返回值各触发一次，第二次会把刚编辑的草稿重置为服务器状态（trace 定位到 `ApplyState` 末尾的 `RenderSelectedTaskOptions`），现由 `RestoreKeptDraft` + `draftRestored` 守卫。
- 说明：交互桌面上有一个由 `启动HAA图形界面.bat`/直接双击启动的无参数 `HAA.exe`（PID 21636，01:01 启动，用户窗口）锁住了 `bin/Release/.../HAA.exe`，本轮验证构建改输出到 `.tools/wpf-verify/bin`（同一 csproj，Release），未结束该进程。

### 待办 / 未验证

- 真实模拟器任务启动、`preview_frame`、截图按钮仍需实机；本轮仅单元级 RPC 往返与界面渲染。
- 表单对 `inputs` 字段为非数组（后端 schema 个别写成 `"   "`）的子项不渲染，仍可走高级 JSON。

### 补充修复（13:25）

- `HaaBridgeClient.StartAsync`：进程 `FileName` 改为解析后的 `layout.PythonPath`，而不是 `_preferences.PythonPath`。便携模式为了可迁移不持久化绝对路径，导致此前仍以裸 `python` 启动桥接（Build 烟测 PATH 含包内 Python 故未暴露；迁移验证在仅系统目录的 PATH 下失败）。修复后迁移包与开发布局（`.tools/wpf-verify/bin/HAA.exe --smoke-rpc` 自动发现 `D:\dshwork\HAA\MAH-UI\haa_bridge.py`）均 `ok=true`。
- `run.ps1 -SmokeRpc` 改为 `Start-Process -Wait -PassThru` 等待 WinExe 并输出烟测 JSON、返回真实退出码；`run.ps1`/`build.ps1` 存为 UTF-8 BOM。
- 迁移后的便携包主界面截图：`.tools/verify-logs/portable-ui-home.png`（状态栏“便携包 · D:\dshwork\_testrun\HAA-portable-check\HAA\MAH-UI\haa_bridge.py”）。

## wpf-ui 实质性重排与安全高级选项（2026-12-02 14:00–14:47）

> 共享任务 `task-1`，owner `wpf-ui`。写入仍仅限 `HAA-WPF/**` 与本文件；未提交 Git、未结束用户已有 `HAA.exe`、未启动游戏任务。

### 事件与草稿审查结论

- 先复核 `MainWindow.Options.cs` / `MainWindow.xaml.cs`：任务 option 同时存在目标项列表 `[{value,children}]` + `_binding_active` 和单对象 `{value,children}` 两种形态；子项还兼容旧键与纯子项名。此次保留 `RenderOption`、`SelectActiveEntry`、`UpsertEntry`、`RestoreKeptDraft` 和 `update_task_option` 整体回传链路，没有拍平或重建后端数据。
- 任务草稿仍由 `_draftOption` / `_draftModified` 保留；状态双刷新不会覆盖未保存修改。schema 已渲染的顶层键不重复进入高级区，其余字段由结构化编辑器直接修改同一草稿，未知键原样保留。
- 对照 `PostActionSettingMixin.py` 与 `task_flow.py` 修正旧 WPF 的行为回退：并非所有完成后动作都互斥。`close_controller`、`run_program` 可组合；只有 `none` 与所有动作互斥，`run_other` / `close_software` / `shutdown` 构成互斥退出组。

### 具体修改

- `MainWindow.xaml` / `Themes/Controls.xaml`：
  - 按最新 MAA 实图核对改为轻量三栏：左 260（任务队列、完成后摘要+齿轮、Link Start），中 300（任务设置或完成后，单一切换），右侧剩余空间为大日志区；不再使用厚重多卡片和首页作战画面卡片。
  - 白底、轻边框、合理留白，正文 13–14px、辅助文字 12px；日志改成时间/级别+正文，任务名放 tooltip，避免窄窗口固定列挤掉正文。搜索框有明确“搜索”标签，设置搜索有“搜索设置”占位。
  - 去掉重复“完成后”编辑区、状态栏长路径和版本噪音。按用户要求移除右上角神秘连接圆点/文字及“已连接”toast，连接结果只写入日志。
  - 任务无高级字段时直接隐藏整个高级入口，不再显示“没有高级参数”之类多余小字。
- `MainWindow.Options.cs` + 新增 `MainWindow.StructuredEditor.cs`：
  - 删除任务高级 JSON、完成后 JSON 的文本框、双向 JSON 解析和脏标志；正常 UI 不再让用户编辑 JSON 原文。
  - 高级选项默认收起，以布尔框、数字/字符串输入、对象分组、标量列表（一行一项）编辑真实字段；空对象/混合列表只读保留，避免误改结构。
  - 完成后高级区提供 `target_config` 配置下拉、`program_path`、`program_args` 独立控件；其他未知字段继续保留并可按类型编辑。
  - 完成后选择逻辑与后端契约一致，保存完整草稿，避免丢未知字段。
- `MainWindow.Preset.cs` + 自动战斗页：
  - 删除大段 JSON 预览及重复的“配队助手”页签/第二套预设选择器。
  - 同一页展示预设摘要、队伍成员（队长/成员/助战、ID/等级/AR 等）、开场与循环关卡步骤、部署位置；原始内容只在明确点击“复制诊断”时复制。
  - 修正“复制诊断”按钮被顶栏拉高的问题，固定居中 34px 高。
- 设置页：
  - 默认“常规”仅显示自动更新、启动最小化；“运行与资源”使用真实资源下拉并走 `update_base_config`。
  - Python、桥接、项目路径与控制器技术项收进“高级 / 连接”。删除控制器/资源 `FormatJson` 概览和“控制器增量 JSON”编辑器，控制器改为同一套结构化高级字段表单，保存保留未知字段。
- `HaaBridgeClient.cs` / `MainWindow.xaml.cs`：
  - 新增 `close_requested` 事件分支，UI 线程调用正常 `Close()`，由现有 `Window_Closing` 请求桥接 `shutdown` 并清理，不直接杀进程。
  - `start_tasks` 成功即 `SetLocalRunning(true)`，消除首个状态事件前仍可编辑、按钮仍判为 Start 的竞态。Link Start 原位切换“停止”；停止后显示“正在停止 · 完成后处理”并禁止重复点击。
  - 运行中统一禁用配置切换、勾选、增删、移动、任务/完成后保存；最终 `task_flow_finished` 才恢复，提示区分手动停止、未执行、中断、正常完成。
  - 首页实时帧只更新小工具页截图，不再维护重复预览卡。
- `README.md` 已同步新布局、结构化高级字段、完成后组合契约、运行态与验证入口。

### 构建与最终实测

- 验证输出：`HAA-WPF/artifacts/wpf-ui-verify/bin/`，避开用户进程锁住的既有 `bin`。最终命令使用本地 SDK：
  - `.tools/dotnet/dotnet.exe build HAA-WPF/Haa.Wpf.csproj -c Release --nologo -p:OutDir=D:\dshwork\HAA\HAA-WPF\artifacts\wpf-ui-verify\bin\`
  - **最终 Release：0 警告、0 错误**（本轮连续多次构建均通过）。
- 最终二进制真实 RPC `--smoke-rpc`：退出码 0，`ok=true`，应用 `HAA Afterschool Assistant`，任务 **5**、预设 **2**，`get_state` / `ping` / `get_logs` 和优雅关闭正常。结果：`HAA-WPF/artifacts/rpc-smoke-ui.json`。
- 最终 `--form-probe=地城作战`：退出码 0，stderr 空；仍能生成列表存储草稿，首个下拉切到第 3 项后 `_binding_active.choose_stage_dungeon=池袋地下大迷宫`，新目标条目与其他子项保留；单对象存储代码路径未改。该探针不保存、不写配置。
- 新增最终 `--advanced-probe`：退出码 0，`ok=true`；`combinedCloseController=true`、`combinedRunProgram=true`、`exclusiveExit=true`、`runOtherCleared=true`，任务/完成后未知字段均保留，`rpcWrites=0`。结果：`HAA-WPF/artifacts/advanced-probe-v4.out.log`。
- 源码扫描未发现 `TaskAdvancedJsonTextBox`、`PostActionJsonTextBox`、`PresetJsonTextBox`、`RuntimeJsonEditor`、“高级 JSON”或“控制器增量 JSON”残留；所有验证 stderr 日志未检出 `HAA_UI_ERROR` / 异常。

### 最终截图与 read_image 自审

以下均由最终或同轮验证二进制真实连接后端渲染，退出码均为 0，未启动任务：

- `HAA-WPF/artifacts/main-window-home-v5.png`：默认首页，三栏清晰，无右上连接提示、无状态栏路径/版本；连接信息只在日志中。
- `HAA-WPF/artifacts/main-window-home-dungeon-v5.png`：地城任务设置，下拉、输入和子项可读，保存/重置可见，右日志不再被三固定列挤压。
- `HAA-WPF/artifacts/main-window-post-actions-v5.png`：完成后单一编辑区与高级选项，只有复选框、配置下拉和程序字段，无 JSON 原文。
- `HAA-WPF/artifacts/main-window-combat-v5.png`：6 名成员、3 个动作步骤与部署摘要；复制诊断按钮高度已修正。
- `HAA-WPF/artifacts/main-window-settings-v5.png`：默认常规设置与明确搜索占位。
- `HAA-WPF/artifacts/main-window-settings-runtime-v5.png`：资源下拉和保存按钮，无 JSON。
- `HAA-WPF/artifacts/main-window-settings-connection-v5.png`：技术路径只出现在高级类别，控制器高级选项默认收起。

### 仍需实机 / 主流程验证

- 未点击 Link Start、停止或任何游戏动作；真实模拟器任务执行、完成后组合动作实际生效、`close_requested` 实发、最终完成/中断通知、预览帧和 ADB 截图仍需交互桌面与设备验证。
- 本轮 smoke 为只读 RPC，form/advanced 探针均为零写入；未额外改写用户配置。既有 `update_task_option` / `update_base_config` 路径保留，主流程可在便携最终构建上再执行写入后恢复的 roundtrip。
- 用户原有 `HAA.exe` 始终未结束；所有截图和验证进程均为本次独立输出目录中的实例，并已正常退出。
- lead 最终写入回归补充：真实桥接地城草稿写入/回读 `ROUNDTRIP_OK`，随后 `RESTORED_OK`；完成后 `close_controller + run_program + close_software` 组合、程序字段及未知 `future_field` 均 `POST_ACTION_ROUNDTRIP_OK`，随后 `POST_ACTION_RESTORED_OK`。两次均优雅 EXIT 0，未执行任何配置的动作。
- 最终便携 Build/Verify 均通过；从快速 EXE 解压并迁移后的新 WPF 已真实渲染 `.tools/verify-logs/portable-ui-home.png`，clean/dev-prefs RPC、BAT 与兼容 ZIP RPC 均 tasks=5、presets=2。

## 基于 MAA v6.23.2 的 MVVM 彻底重构（18:40–21:36）

- 删除旧 `MainWindow*` 与 `Themes/Controls.xaml`，改为 `RootView`、`Views/`、`ViewModels/`、`IHaaBackend` 和独立应用服务；使用 MAA 同版本 HandyControls/Stylet/CalcBinding/gong-wpf-dragdrop。首页无后端常驻状态与任务计数，任务/完成后设置互斥，自动战斗为结构化只读摘要。
- 真实截图复核并修复设置分节 DataContext 错绑、更新 ProgressBar 双向绑定只读属性、自动战斗行重叠、任务/完成后面板同时显示。截图位于 `.tools/ui-refactor/`。
- 用户指出齿轮像垃圾桶且不对齐后，按 MAA 原模板改成整行命中区、16px 右对齐双态齿轮；复制/重命名/删除只在悬停时于齿轮左侧独立占位，`gear-home.png` 与 `gear-post.png` 已复核。
- `HaaBridgeClient` 拆为 `ProcessSupervisor`、`JsonRpcTransport`、`BridgeEventDispatcher` 组合门面；新增 `hello` 协议 1、方法/事件能力、旧后端诊断降级与新后端能力缺失错误。真实组件化 RPC 结果：protocol=1、tasks=5、presets=2。
- 宿主版本使用 InformationalVersion；偏好归程序目录 `config/ui-settings.json`，保存失败可见；`PackageIntegrity` 消费 filelist 并在缺文件时给出完整 ZIP 修复提示。
- 更新 ViewModel 修正自动下载被 Checking 阻止、自动下载越过自动安装选择的问题；下载与安装可分离，支持本地 manifest 相对路径、大小/SHA-256、pending 与手动安装。
- 新增 `HAA-WPF.Tests` 纯 Console 测试项目（无测试框架 NuGet），FakeBackend 驱动真实 VM。最终结果 **68/68 passed, 0 failed, 0 skipped**，覆盖 Draft 两种存储/子项/未知字段、任务增删改/三态/拖拽、防抖/运行写保护、RunOnce/RunFromHere 参数、完成后组合、full/OTA 下载与 pending、完整性检查；没有启动真实游戏任务。
- 真实 ADB UI 探针新增 `--capture-connect`。早先设备在线时已验证 emulator-5554 连接和抓帧；本轮 19:25 复测时 `adb devices -l` 为空，UI 正确显示失败而非假成功。最终便携包设备在线复测仍单独记录。

## 2026-12-03 独立 C# 更新器宿主接入

- `UpdateService` 不再启动 Windows PowerShell。正式路径为 `updater/`（发行时完整自包含）→ `update/runner-<guid>/`（本次安装独立副本）→ `HAA.Updater.exe`，工作目录也是 runner；参数全部通过 `ArgumentList` 以名称/值对传递。
- 启动前确认 pending 包存在，复制后核验 updater apphost/dll/deps/runtimeconfig 和 coreclr/hostfxr/hostpolicy；更新器源树含重解析点时拒绝暂存。pending 不因进程已启动而提前删除。
- 新增进程启动注入回归，实际复制临时 updater 树但不执行更新：验证全部旁车、递归文件、独立路径、工作目录、七个命名参数和 PowerShell 完全缺席。全量结果由此前 70 项基线增至 **71/71 通过**（本地 SDK 的 APPDATA/LOCALAPPDATA/TEMP/NuGet 均隔离到 `.tools`）。
- 实际发行包的 pending 自动安装、重启、第二实例提示与结果消费仍需在新 Build 后运行隔离集成脚本，当前不把单元回归当作该链路已完成。
- 用户随后要求唯一 HAA.exe、不要旧版备用入口。`PreferencesStore` 已删除 LocalAppData `wpf-settings.json` 读取，只使用程序目录 `config/ui-settings.json`；找不到 Python/项目目录会明确报错，不再回退系统 Python。`HaaBridgeClient` 删除无 `hello` 时的旧协议降级，协议/能力不满足即失败。构建与运行文档不再提供 BAT/PS/Qt 入口。
- 宿主程序崩溃并恢复后，以上改动随 WPF Release 重建再次实测 **71/71 通过、0 skipped**。真实包 pending/单实例/缺文件提示仍待新后端与新 Build 集成验证。

## 2026-12-03 最终 WPF 集成验收

- `tools/pending_update_probe.py` 已在新发行包隔离副本上完整通过：FULL pending 安装后自动重启并显示真实主窗，第二实例收到“已在运行”提示而第一实例继续运行，实际删除 `MAA-LICENSE.txt` 后出现含文件名及完整 ZIP 修复引导的模态框；宿主偏好和业务用户数据均保留。
- 缺文件主窗关闭曾实测触发 `InvalidOperationException: VerifyNotClosing`：`ShutdownAsync` 同步完成后，原 `OnClosing` 在同一 Closing 回调栈内再次 `Close()`。`RootView` 现分别记录 shutdown started/completed，清理期间取消重复关闭，完成后 `await Dispatcher.InvokeAsync(Close)`；不再同步重入，也不会因用户重复点击而跳过清理。
- 修复后 WPF Release 与 Console 回归为 **0 警告 / 0 错误，71/71，0 skipped**。最终完整 Verify 的迁移 RPC、真实 UI 截图、默认 TEMP 直接启动，以及 pending 的更新/重启/单实例/缺文件/正常退出全部通过。真实游戏任务、完成后动作和设备抓帧不在本轮执行范围内。

## 2026-12-03 按钮报错修复、Stylet 正式接线与启动齿轮面板（lead）

### 用户报告与根因

- 用户实测：复制/清空日志、任务列表 “+”/全选/清空、Link Start 等**所有按钮全部报错**（`View.ActionTarget not set on control ... Button`；“+”菜单报 `'ActionExtension' 對 'Setter.Value' 而言是無效的`）。根因：重构后视图仍用普通 DataTemplate 实例化，从未经过 Stylet ViewManager，`{s:Action}` 找不到继承的 ActionTarget；`s:Action` 标记扩展本身也不能放进 Setter.Value。
- 用户要求启动游戏任务的齿轮“像 MAA 一样”（启动设置+连接设置面板），并指出启动面板与地城选项表单重叠。

### Stylet 正式接线（按 MAA v6.23.2 实做）

- `App.xaml`：改为 MAA 同款 `<s:ApplicationLoader><s:ApplicationLoader.Bootstrapper><root:Bootstrapper/>`（位于 MergedDictionaries 内），`App.xaml.cs` 只剩 `base.OnStartup(e)`。
- 新增 `Bootstrapper : Bootstrapper<RootViewModel>`：`OnStart`（编码、偏好加载、`--smoke-rpc` 标志、单实例互斥、pending 更新、完整性检查），`ConfigureIoC` 绑定 `DesktopPreferences`/`PreferencesStore`/`IUserDialog`/`IFileDialogs`/`IHaaBackend`，`Launch`（启动问题上报 → `DisplayRootView` → 最小化/初始化/截图与探针），`OnExit` 释放互斥锁，`OnUnhandledException`（先 Handled，捕获/探针模式禁弹窗）。原 App.xaml.cs 的捕获、`RunBridgeSmokeAsync`、互斥锁逻辑全部迁入。
- `RootView.xaml`：删除 DataTemplate 映射，ContentTemplate 改为 `<ContentControl s:View.Model="{Binding}"/>`（由 ViewManager 定位视图并设置 ActionTarget）。`Views/SettingsView.xaml` 嵌套分节视图显式 `s:View.ActionTarget`。
- `TaskQueueView.xaml`：“+”菜单 ItemContainerStyle 的 Setter 改用 `{Binding AddTaskQueueTaskCommand, Source={x:Static vm:TaskQueueViewModel.Current}}`（命令为 Stylet `CommandAction`），ContextMenu 项 `Target={x:Static vm:TaskQueueViewModel.Current}`；选项控件改为 MAA 式 `hc:InfoElement.Title` 带标题控件（ComboBox 样式 `BasedOn="{StaticResource {x:Type hc:ComboBox}}"`，标题才渲染）。

### 启动齿轮面板

- 新增 `StartupSettingsViewModel` / `StartupSettingsView`：任务 `entry == "Startup.Entry"` 时齿轮显示该面板（与任务参数、完成后面板互斥）。内容为 MAA 开始唤醒同款：启动设置（客户端类型、模拟器路径+浏览、附加参数、等待模拟器秒数）与连接设置（连接配置下拉、ADB 路径+浏览、连接地址、触控模式、LD 截图增强→LD 路径/实例编号、自动检测、截图测试、保存截图、预览图）。
- 编辑防抖 450ms 后整体回写 `update_base_config kind=controller` 的当前 controller 节，保留未知字段；触控模式下拉把原始掩码映射为 自动(-9)/Minitouch(2)/MaaTouch(4)/AdbTouch(1)，未知掩码显示“当前设置”不写回；LD 增强开启 = `screencap_methods | 64` + `config.extras.ld{enable,path,index}`，关闭时仅在掩码恰好为 64 时复位 -57，保留其它位与 `mumu` 等未知 extras。
- 截图测试 `connect_adb` 携带当前 adb/地址/名称/输入/截图方法与 config；`InitializeAsync` 空闲时自动 `detect_adb_devices`（只读）。

### 子项渲染修复

- 以后端 `Option_Service` 为准确认 `children[case]` 只有两种真实形态：1 个子项时是**子项 schema 本体**（含 `name`/`type`），≥2 个时是 **schema 列表**；映射形态仅作兼容保留。此前把单子项本体当映射遍历，地城 `自动选地城 → custom_stage_dungeon` 等子项永远不渲染。
- 子项不再按 `depth>0` 归入高级字段，改为**内联缩进**渲染在常规列表（与 MAA/原 MAH 一致）；schema 无高级标记时“高级设置”开关禁用。inputs 组标签：无组标签用输入项标签，单输入组用组标签，多输入组用「组 · 项」（修复领取奖励里两个 作戰 JSON 无法区分）。
- 启动面板重叠修复：`Visibility` 改绑 `ElementName=SettingsRoot` 的 `DataContext.HasStartupSettings`。
- 新增 `--action-probe`：遍历 4 页全部命令源做 `CommandAction.CanExecute` 检查，并真实点击复制/清空/任务齿轮/完成后齿轮/置顶/高级设置，可叠加 `--capture-connect` 做真实连接。

### 验证

- Release 构建 **0 警告 / 0 错误**；Console 回归 **81 passed / 0 failed / 0 skipped**（新增 7 项启动 VM、3 项子项形态回归；旧计数 71 → 81）。
- `ACTION_PROBE pages=4 commands=92 failures=0`；真实点击全部成功；`ACTION_CONNECT success=True preview=True address=emulator-5554`（真实 LDPlayer，约 5.7–8.5 秒）。
- 截图复核：`.tools/ui-fix/panel-reward4.png`（檢查週年特別任務=是 内联展开 是否使用體力藥/經驗關卡設定·選擇隊伍/經驗關卡設定·作戰 JSON/金幣關卡設定·…）、`panel-dungeon4.png`（18 字段内联，使用燈油/選擇隊伍/基礎信息·角色名稱 等标签可辨）、启动面板不重叠。
- 已知边界：全接口唯一 `checkbox` 选项（地城 `use_formation`）仍按单选下拉展示（与旧 WPF 一致），存储为单值而非列表，记录在 `设计矩阵.md` 3.1。
- 未启动真实游戏任务与完成后动作；`git` 提交由 lead 统一执行。

## 2026-12-03 手动实测返工（跨线程弹窗/空列表/启动耗时，lead）

### 跨线程集合修改（图1/图2）

- 根因：启动面板 `ScheduleSave` 与任务选项 `RestartDelay` 的防抖保存经 `Task.Run` 在后台线程执行 `ApplyState`/`ApplyTasksResult`，直接重建 `ObservableCollection`（Resources/AddressHistory/TaskItemViewModels），触发 CollectionView 跨线程异常弹窗，连带 SelectedItems 异常。
- 修复：`TaskQueueViewModel.OnUi`——`Application.Dispatcher.Invoke` 回到 UI 线程，测试宿主（无 Application）直接执行；`SaveAsync`/`SaveTaskOptionsAsync` 集合操作统一走它。
- 探针新增真实下拉往返编辑回归：地城齿轮 → `combo.SelectedIndex 1->0`（走 SelectedValue→VM→防抖保存链路）→ `FindWindow("#32770")` 检测两类错误弹窗 → 重新查找重建后的下拉改回原值（用户配置零污染）。结果 `crashDialog=False`，`failures=0`。

### 启动耗时与“空白几秒”

- 实测分解：spawn→ready **3.47s**（Python 冷启动+maa 导入），hello 0.00s，get_state 0.02s；总计约 **7.6s** 到内容。
- `HaaBridgeClient.WarmUp`：进程启动与读取循环拆分出来，在 `Bootstrapper.OnStart`（偏好/互斥/pending 门禁之后）即启动后端，让 Python 冷启动与 .NET 窗口创建并行；`StartAsync` 幂等复用。实测启动到内容 **7.59s → 4.54s**。
- 加载占位：首个状态到达前（`BackendReady=false`）左列任务区与中栏显示“正在连接后端…”；`HasNoSettings` 收紧为 `BackendReady && 未选中`，避免“点击齿轮”提示在加载期误导。
- 打包实证截图（仓库外隔离副本、全新配置）：home（列表 5 任务即时渲染，占位不再空白）、dungeon（10 字段+内联子项）、reward（7 字段）、startup（启动面板）；`ACTION_DETECT devices=1`（注册表发现）。

### 验证

- Release 0 警告/0 错误；Console **82/82**；探针 92 命令源 0 失败、编辑往返无弹窗；打包 probe `pages=4 failures=0`。

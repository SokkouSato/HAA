# 03 · `Haa.Wpf` 从零重写规范（对标原版 MAA v6.23.2）

> 目标：复刻原版 MAA v6.23.2 的清爽视觉、顺手交互与稳定度，同时彻底根除旧 `HAA-WPF` 的全部崩溃、卡顿与假接线。  
> 只读参考：`D:\dshwork\_reference\MaaAssistantArknights\src\MaaWpfGui`

---

## 1. 技术栈与架构铁律

- **TFM**：`<TargetFramework>net10.0-windows</TargetFramework>`（**禁止**用 `net10.0-windows10.0.17763.0`，立省 22.5 MB `Microsoft.Windows.SDK.NET.dll`）。
- **精简 NuGet 依赖**：
  - 保留：**`HandyControls 3.7.0`**（白底轻边框、橙黄主题、`hc:Window`/`hc:ComboBox`/`hc:TextBox`/`hc:NumericUpDown`/`hc:ButtonGroup`/`hc:Divider`/`hc:SearchBar`）、**`gong-wpf-dragdrop 4.0.0`**（任务列表拖拽排序）。
  - **彻底移除**：`Stylet 1.3.7`（已停更 `net452`）、`CalcBinding 2.5.2` + `DynamicExpresso.Core`（`net45` 运行时表达式编译）、`Microsoft.VisualBasic.Interaction.InputBox`（改用极简原生 WPF 重命名弹窗）。
- **零依赖原生 MVVM**：在 `Haa.Wpf/Infrastructure/` 自建 ~120 行清晰底座：`ObservableObject`、`RelayCommand`、`AsyncRelayCommand`、`IUiDispatcher`（生产为 `WpfDispatcher`，测试为同步 `ImmediateDispatcher`）。
  - **零静态单例**（彻底消灭 `TaskQueueViewModel.Current`）。
  - **零 `{s:Action}` / `View.ActionTarget` 报错风险**（全部使用标准 `Command="{Binding ...}"`）。

---

## 2. 必须根治的 5 类旧版缺陷（验收硬指标）

| # | 旧版实测缺陷 | 新架构根治铁律 |
|---|---|---|
| **1** | **改任意选项弹双窗**（`CollectionView` 跨线程 + `SelectedItems` 单选模式异常） | 1. **所有 VM 属性与 `ObservableCollection` 变更 100% 在 UI 线程执行**；禁止用 `Task.Run` 跑防抖写盘再回调改集合（配置写盘由 `ConfigStore` 在后台静默写快照，不回推重建 UI 列表）。<br>2. **禁止在 `ComboBox.SelectedValue` setter 同步调用 `NormalFields.Clear()`**：切换选项触发子项增删时，使用 **就地差异插入/移除子项（保留父项实例不动）**，或通过 `DispatcherPriority.Normal` 异步排队更新子项列表，绝不撕毁正在回调栈上的 `ComboBox` 视觉树！<br>3. 自动化探针/测试**严禁吞掉 `DispatcherUnhandledException`**，任何未处理异常必须直接判测试失败。 |
| **2** | **手动选 ADB 报错 / 输入框不刷新 / 三处连接状态打架** | 1. **全局唯一 `ConnectionViewModel`**（借鉴 MAA `ConnectSettingsUserControlModel`）：「启动游戏齿轮面板」「设置 → 连接设置」「小工具 → 截图测试」三处绑定同一实例，任何一处修改即时同步。<br>2. 彻底修复 `SetText` 属性名写错的问题，标准 `SetProperty` 显式通知属性名。<br>3. 禁用同时双绑 `SelectedItem` 与 `Text` 到不同类型对象（`DeviceInfo` vs `string`）：设备选择下拉与地址可编辑下拉**分离**，绝不再把 `"雷电模拟器 · emulator-5554"` 填进 `Address`。<br>4. 浏览非 `adb` 文件名时给出温和确认提示（仿 MAA）。 |
| **3** | **启动需要 4.5–7.6 秒才加载完组件** | 1. **< 150 ms 窗口立即可交互**：`App.OnStartup` 仅做单实例互斥 + Pending 更新移交 → 立即加载 `ConfigStore`（< 5 ms）+ `InterfaceLoader`（< 5 ms）→ `Show()` 主窗，首页任务清单与所有选项**首帧即完整渲染**，不再出现“正在连接后端…”空白等待。<br>2. `PackageIntegrity.Check` 挪到主窗显示后 `Task.Run` 异步执行（仿原版 MAA `RootViewModel.cs:123`）。<br>3. 启动期间 **0 次 Python 进程启动、0 次阻塞网络请求**；更新检查在窗口显示后后台异步执行。 |
| **4** | **未检测到模拟器时点 Link Start 卡死且无报错** | 1. 点击 `Link Start!` 先走 `Haa.Core.Runner` 秒级预检；异常/未发现设备/空队列必须同时写入标红日志 + 顶部提示条/Growl 提示，并在 `try/finally` 中**保证复位运行态**。<br>2. 停止按钮具备超时熔断与进程清理保障，绝不永久卡在“停止”。 |
| **5** | **设置左栏点击无反应 / 日志 $O(N^2)$ 卡顿 / 23 KB 脆弱弹窗补丁** | 1. 设置页左栏分类真正绑定选中并平滑滚动定位到对应分节，搜索框实时过滤高亮（参考 MAA `SettingsView.xaml`）。<br>2. 日志区使用虚拟化 `ListBox` / 增量追加（$O(1)$），支持“精简合并 / 展开全部”与“纯文本 / 卡片”即时切换，切换时按需构建，不再每条日志重建 800 张卡。<br>3. `+` 添加任务按钮使用标准 WPF `ContextMenu` / `Popup(StaysOpen="False")`，删除 23 KB `PopupDismissController`/`MenuButton`。 |

---

## 3. 四页结构与交互规范（对齐 MAA v6.23.2）

- **窗口外壳（`MainWindow.xaml`）**：
  - `hc:Window` 自定义非客户区标题栏：左侧显示版本更新彩字提示（仅检测到新版本时可见），中间显示 `HAA {HostVersion} · 资源 {ResVersion} · {Address}`，右侧置顶按钮（📌）+ 标准最小化/最大化/关闭。
  - 顶部 4 个下划线标签页：**一键长草** / **自动战斗** / **小工具** / **设置**（无多余竖向滚动条、无底部“后端已连接”技术状态条）。
- **Tab 1：一键长草（`TaskQueueView`）** — 经典三栏（比例响应缩放，避免硬编码窄宽导致的留白与裁切）：
  - **左栏**：任务队列（运行状态色：进行中/完成/失败/跳过；三态 CheckBox；整行点击命中 16px 右对齐双态齿轮；悬停在齿轮左侧显复制/重命名/删除；右键菜单含单次运行/从此处运行/上移/下移/复制/重命名/删除；拖拽排序）+ 底部 `[+ | 全选 | 清空]` + 完成后摘要与齿轮 + `Link Start!` / `停止` 原位切换按钮。
  - **中栏**：互斥显示当前选中任务的面板（① 启动游戏 → MAA 同款启动+连接设置面板；② 普通任务 → Schema 驱动内联缩进表单，支持常规/高级切换；③ 完成后 → 组合勾选面板），底部固定单组常规/高级切换开关。
  - **右栏**：复制 / 清空 / 精简合并 / 卡片开关 + 虚拟化实时日志列表（默认精简合并展示，展开看全部原始日志）。
- **Tab 2：自动战斗（`CopilotView`）**：预设下拉选择 + 结构化只读摘要（队伍成员、开场/循环动作、部署位置）+ 复制诊断。
- **Tab 3：小工具（`ToolboxView`）**：MAA 风格顶部药丸切换器（连接与实时截图测试 / 调试图像清理），复用全局 `ConnectionViewModel`，截图直接由 `Haa.Core.Maa` 内存零拷贝渲染至 `WriteableBitmap`，支持一键保存 PNG。
- **Tab 4：设置（`SettingsView`）**：左栏（搜索框 + 分类列表 + 底部`显示/隐藏高级设置`）+ 右栏连续分节滚动（连接设置 / 运行与资源 / 界面与日志（含精简日志默认开、截图保留天数 1–30 天）/ 更新设置（宿主+资源版本、渠道、检查/下载/安装完整包或 OTA 进度）/ 关于 / [高级] 方案配置切换 / [高级] 性能与 Agent 超时）。

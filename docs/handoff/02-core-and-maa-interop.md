# 02 · `Haa.Core` 模块设计与 `MaaFramework` 原生对接

> 原则：高内聚、低耦合、零 WPF 依赖、零全局可变单例、全部核心逻辑可由 `Haa.Core.Tests` 在无 UI 环境下单测。

---

## 1. `Haa.Core` 六大高内聚模块

### 模块 1：`Haa.Core.Interface`（兼容 `interface.json` V2）
`assets/interface.json` 实测体量极精简：**5 个任务**（`Startup.Entry`、`Dungeon.Entry`、`Combat.Entry`、`CheckWeeklyMissions.Entry`、`Reward.Entry`）、**4 个资源包**（`Official_CN/EN/TW/JP`）、**28 个选项**（`select`: 5、`switch`: 5、`input`: 16、`checkbox`: 1、`show`: 1）、**1 个 Agent**（`identifier: "HAA"`）。
- `InterfaceLoader`：解析 `interface.json` 与 `resource/**/interface_{lang}.json`（`$key` 多语展开，只读一次并缓存）。
- `OptionCompiler`：将用户勾选任务 + 选项值编译为标准 `pipeline_override` JSON：
  - 完整支持 `select` / `switch` / `checkbox` / `input`（含 `verify` 正则与多 `inputs`）/ `show`（按 `json_path` 读 `data/state.json`，兼容 `HAA` 节优先、缺失时回退 `MAH`）。
  - 正确处理 `children` 嵌套子项（区分单子项 schema 本体与子项列表两种形态），并在编译阶段忽略未激活分支的数据（但配置存储中**保留**未激活分支历史值）。
- `PresetRepository`：扫描并解析 `assets/data/auto_combat/**/*.json` 与用户 `data/auto_combat/` 预设（只读摘要模型）。

### 模块 2：`Haa.Core.Config`（选项 4A：干净 `config/haa.json`）
仿照原版 MAA `Configuration/Factory/ConfigFactory.cs`：
- **单一数据源**：`HaaConfig`（含 `Version`、`ActiveProfileId`、`Ui` 偏好、`Update` 偏好、`Profiles` 列表；每个 `Profile` 含 `Connection`、`Resource`、`Tasks`、`PostAction`、`Runtime`）。
- **任务选项干净存储**：每个任务存 `Dictionary<string, OptionValue>`（`Value` + `Inputs` + `Children`），彻底告别 MFW 的 `[{value, children}] + _binding_active + _speedrun_* + 加密树`。
- **防抖原子写盘**：200 ms 防抖（无跨线程 UI 回调），先写 `haa.json.tmp` 再 `File.Replace` 生成 `haa.json.bak`；读取损坏时自动回退 `.bak`。
- **一次性旧配置迁移器（`LegacyConfigMigrator`）**：若 `config/haa.json` 不存在但检测到旧 `config/multi_config.json` 或 `config/ui-settings.json`，自动提取 ADB 路径/地址/模拟器路径/资源/已勾选任务与界面偏好生成 `haa.json`。

### 模块 3：`Haa.Core.Maa`（薄 `[LibraryImport]` P/Invoke，同进程直调）
参考原版 MAA `Services/MaaService.cs`（~100 行）与 `.venv\Lib\site-packages\maa\{controller,resource,tasker,agent_client,buffer,define}.py`：
- 只封装 HAA 实际需要的 ~35 个 C API：
  - **Global / Buffer**：`MaaGlobalSetOption`、`MaaStringBuffer*`、`MaaImageBuffer*`（`MaaImageBufferGetRawData` / `Width` / `Height` / `Channels` — **零拷贝直接构造 WPF `WriteableBitmap`，消灭 `Pillow` + Base64**）。
  - **Controller**：`MaaAdbControllerCreate`、`MaaControllerDestroy`、`MaaControllerPostConnection`、`MaaControllerPostScreencap`、`MaaControllerCachedImage`、`MaaControllerStatus`、`MaaControllerWait`。
  - **Resource**：`MaaResourceCreate`、`MaaResourceDestroy`、`MaaResourcePostBundle`、`MaaResourceSetOption`、`MaaResourceStatus`、`MaaResourceWait`。
  - **Tasker**：`MaaTaskerCreate`、`MaaTaskerDestroy`、`MaaTaskerBindResource`、`MaaTaskerBindController`、`MaaTaskerPostTask`、`MaaTaskerPostStop`、`MaaTaskerRunning`、`MaaTaskerAddSink`。
  - **AgentClient**：`MaaAgentClientCreateV2` / `CreateTcp`、`MaaAgentClientDestroy`、`MaaAgentClientIdentifier`、`MaaAgentClientBindResource`、`MaaAgentClientRegister*Sink`、`MaaAgentClientConnect`、`MaaAgentClientDisconnect`、`MaaAgentClientAlive`、`MaaAgentClientSetTimeout`。
- **必须修复的 `MaaFw` 掩码陷阱**：C API 直接接收 `UInt64` 位掩码（`screencap_methods` / `input_methods`），**绝对不要**像旧 Python `IntEnum` 那样做枚举构造校验；开启 LD 增强时传 `screencap | 64`（`EmulatorExtras`）与 `extras.ld`（附连接时解析的进程态 `pid`，**不写回配置文件**）。
- **接口抽象**：定义 `IMaaSession` / `IMaaRuntimeFactory` 接口，使 `Runner` 100% 可用 Fake 实现进行单元测试。

### 模块 4：`Haa.Core.Emulator`（仿原版 MAA `Helper/WinAdapter.cs` + `EmulatorHelper.cs`）
彻底解决“自动检测为空 / 手动选择报错 / 离线无法配置”：
1. **阶段 1 — 运行进程直扫（< 50 ms）**：枚举运行中进程（`dnplayer` 雷电、`MuMuPlayer`/`MuMuNxDevice` MuMu 12、`HD-Player` 蓝叠、`Nox` 夜神、`MEmu` 逍遥）→ 读取 `MainModule.FileName` → 按厂商相对路径表定位对应 `adb.exe` / `HD-Adb.exe` / `nox_adb.exe`。
2. **阶段 2 — 注册表离线安装兜底**：读取雷电（`HKCU\Software\leidian\ldplayer14/ldplayer9`）、MuMu、蓝叠注册表 `InstallDir`，即使模拟器未启动也能发现 `adb.exe` 与模拟器启动程序路径（如 `dnplayer.exe` + `vms/config/leidian{i}.config` 推导 `emulator-{5554+2*i}`）。
3. **阶段 3 — 并发 `adb devices -l` 与按需端口探测**：对候选 `adb.exe`（优先包含用户当前手动填写的 `adb_path`！）并发执行 `adb devices -l`（单次超时 3s）；若在线列表为空，再对常见端口（`127.0.0.1:16384/7555/5555/62001/21503`）并发 `adb connect`（超时 2s）后复查。
4. **阶段 4 — LD 增强 PID 解析**：按 MAA 实践先查 `ldconsole.exe list2`（缺失再试 `dnconsole.exe`），失败回退安装目录下唯一运行中 `dnplayer.exe` PID；解析结果仅用于本次连接，不落盘。
5. **手动配置保护**：用户手动填写或浏览选择的 `adb_path` / `address` **绝不被自动检测静默覆盖**；连接 TCP 地址前自动补做一次 `adb connect <address>`。

### 模块 5：`Haa.Core.Runner`（任务执行、预检、Agent 托管与日志合并）
- **Link Start 秒级预检（绝不卡死）**：
  1. 检查是否有勾选任务（0 个 → 立即标红提示并保持空闲）。
  2. 检查/自动解析 ADB 路径与地址（缺失且无可用模拟器 → 若配置了 `emulator_path` 则拉起模拟器并倒计时等待；否则**立即**在日志区标红并弹出明确提示，保持空闲）。
  3. 仅在预检通过后才加载 `MaaResource`、连接 `MaaAdbController`（**必须带显式连接超时如 15s，且不在互斥锁内阻塞等待，彻底消除旧 `_lifecycle_lock` 死锁！**）、移除旧 `task_flow.py` 硬编码的 `sleep(5)`。
- **Agent 生命周期**：按 `interface.json` 的 `agent` 定义，以包内 `runtime/python/python.exe` 启动 `agent/main.py <identifier>`，通过 `MaaAgentClient` 绑定到 `Resource`/`Controller`/`Tasker`；实时读取 Agent stdout/stderr 经 `LogCompactor`（移植既有日志精简合并、去 ANSI、服务切换合并逻辑）送入 UI 事件流；结束或停止时优雅 `Disconnect` + 等待退出 + 超时终止进程树。
- **完成后动作**：保留既有组合契约（`close_controller`/`run_program` 可组合；`none` 全局互斥；`run_other`/`close_software`/`shutdown` 互斥退出组），并支持“跳过出错时执行”。
- **调试清理服务**：保留日志截图按保留天数（默认 1 天）与上限自动清理。

### 模块 6：`Haa.Core.Update`
沿用已验证的 manifest（完整 ZIP + SHA-256 OTA）、`PendingUpdateStore`、完整性检查（异步后台执行）与 `HAA.Updater.exe` 独立副本（`update/runner-<guid>/`）调度逻辑。

---

## 2. `src/agent/` 定向提速项（不改业务算法，保持 239 项测试全绿）

1. **替换 `src/agent/utils/logger.py` 中的 `loguru(enqueue=True)`**：实测该文件导入耗时 **618.6 ms**（占 Agent 总导入 660.6 ms 的 **93.6%**）。改用标准库 `logging` + 兼容接口（`logger.info/debug/warning/error` + 去 ANSI），Agent 启动直接压到 **< 50 ms**（同时可移除 `loguru` 依赖）。
2. **修复 `recutils.py` / `select_support.py` 启动期 10 条无意义 `ERROR`**：启动时读取不存在的 `assets/index/{ui,characters,ar}.json` 导致刷报错，改为存在时才加载或降级为 `debug`。
3. **验证 `numpy` 实际使用面**：`MAH/agent` 中仅极少数位置（如 `special_daily_reward.py` 与 MaaFw 图像数组）使用 `numpy`；保留兼容的前提下不引入任何重型依赖。

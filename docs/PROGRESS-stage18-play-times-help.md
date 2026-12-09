# HAA 开发进度补充记录：挑战次数问号说明（四语）

> 本文档接续 [`docs/PROGRESS.md`](./PROGRESS.md)，用于记录「在未提交改动基础上追加」的这一小步；
> 历史阶段（Stage 1–11）详见 [`docs/PROGRESS-legacy.md`](./PROGRESS-legacy.md)。

## 一、之前的改动总结

### 1. 已提交的最近里程碑（`git log`）

| commit | 内容 |
| --- | --- |
| `2f3ac16` | **v2.1.2**：更新器不再强制要求 `HAA.dll`（单文件发布）；更新包按 SHA-256 本地缓存复用；黄金洞窟进入后文本不符则报错并返回主页（`DungeonFail`）。 |
| `18cc887` | **v2.1.1**：助战选择修复（扫描前先回顶、重定位失败不再沿用过期坐标点击，避免选错助战）；黄金洞窟加入专用滑动/探索回退，防止卡死或误入其他地城。 |
| `750be8a` | `fix(ui)`：顶部 `CombatTeamField` 改用 `NullToVis` 资源控制可见性。 |
| `bd06619` | **v2.1.0 stable**：`TeamSelect` 弹窗就绪等待与 `Team N` 严格 OCR；「选择队伍」上移至配队方案/自动战斗之前。 |
| `fb556fd` | Canary 通道、替补位 `[ERR]` 修复、详细日志粘底滚动、上游 MAH v2.1.0 同步与戌孝图标。 |
| `319278f` | 软件/资源更新分离（GitHub Releases）、`PreDrink` 体力失败修复、分级持久 Toast、GPL-3.0 协议。 |

更早的 Stage 1–17 详见 `PROGRESS.md` / `PROGRESS-legacy.md`（骨架、战斗配队引擎、助战选择、Toast、定时执行、多模拟器/增强触控、自定义主题色、更新公告、GitHub 发布等）。

### 2. 本次工作区中**已存在但尚未提交**的改动

| 文件 | 改动 |
| --- | --- |
| `assets/resource/base/interface_zh.json` | `play_times_description` / `play_times_input_description` → 「挑战次数大于等于 2 时将使用官方连战功能，直到消耗完你所设置的体力补充液。」 |
| `assets/resource/resource_tw/interface_tw.json` | 繁体中文同义文案（「大於等於 2 時將使用官方連戰功能…」）。 |
| `assets/resource/resource_jp/interface_jp.json` | 日文同义文案（「挑戦回数が 2 以上の場合は公式の連戦機能を使用し…」）。 |
| `assets/resource/resource_en/interface_en.json` | 英文同义文案（「When the count is 2 or more, the official auto-repeat feature is used until…」）。 |
| `src/Haa.Wpf/Infrastructure/Converters.cs` | 新增 `BitmapHelper.LoadFrozenBlackIcon(path, decodeWidth)`：加载透明底图标并把所有不透明像素置黑（保留 alpha），带 `IconCache` 缓存。 |
| `src/Haa.Wpf/ViewModels/CopilotViewModel.cs` | `CommunityOptionViewModel.Icon` 改用 `LoadFrozenBlackIcon`（配队页社区选项图标染黑）。 |

> 注意：当时四语文案**已经写入**，但界面上的问号说明属于「按 key 白名单」选择性显示，
> `play_times` 不在白名单里，因此界面上看不到任何「?」——这正是本次要补的缺口。

---

## 二、本次完成的工作：挑战次数 `?` 问号说明

### 1. 定位到关键机制

- **帮助徽标门控**：`src/Haa.Wpf/ViewModels/OptionFieldViewModel.cs`
  - `HelpOptionKeys`（`HashSet<string>`）：`?` 只有出现在该白名单中的选项才会显示，逻辑为
    `public string HelpBadgeText => HelpOptionKeys.Contains(OptionName) ? Description : "";`
  - `HelpSubInputKeys`：子输入框（`inputs[]`）级别的白名单，条件为
    `showHelp: !singleSameLabel && HelpSubInputKeys.Contains(inp.Name)`。
- **输入标签模板**：`src/Haa.Wpf/Views/TaskQueueView.xaml`
  - 输入类选项（input）第 652–655 行为「选项标签 + `controls:HelpBadge HelpText="{Binding HelpBadgeText}"`」；
  - 子输入框模板第 660–665 行为 `ShowLabel` 驱动的标签行 + 小字号 `HelpBadge`；
  - `play_times` 的 `inputs[0].label` 与 `play_times.label` 完全相同（都是「挑战次数」），
    因此 `singleSameLabel == true` → 子标签折叠（`ShowLabel=False`），只会出现**一个**标签——
    即选项级标签行，所以问号必须挂在**选项级**（`HelpOptionKeys`），否则要么看不到、要么重复标签。
- **选项 schema**：`assets/interface.json` 的 `play_times`（`type: input`，`description: $play_times_description`，
  输入项 `挑战次数` 使用 `$play_times_input_description`）。

### 2. 代码改动

| 文件 | 改动 |
| --- | --- |
| `src/Haa.Wpf/ViewModels/OptionFieldViewModel.cs` | `HelpOptionKeys` 新增 `"play_times"`，使「挑战次数」标签右侧出现 `?`，其 Tooltip 取四语 `play_times_description`。 |
| `tests/Haa.Wpf.Tests/Program.cs` | 更新 `OptionField.SelectiveHelpBadgesAndNoDuplicateLabels`：原先断言 `play_times.HelpBadgeText == ""`（旧的「无问号」契约），改为断言子标签仍折叠（`ShowLabel == false`）且 `play_times` 的 `HelpBadgeText` 含「连战」。 |
| `assets/resource/base/interface_zh.json`、`resource_tw/`、`resource_jp/`、`resource_en/`（本次之前已在工作区） | 四种语言的 `play_times_description` / `play_times_input_description` 统一为「挑战次数 ≥ 2 时使用官方连战，直到消耗完设定的体力补充液」。 |

不需要改动 XAML：input 选项模板已经自带 `HelpBadge`，只由 VM 的 `HelpBadgeText` 决定显隐。
`play_times` 的选项级标签与子标签同名，重复标签问题天然规避。

### 3. 验证

- `dotnet build HAA.sln -c Release`（仓库自带 `.tools/dotnet` SDK 10.0.404）：**0 警告 / 0 错误**。
- `Haa.Core.Tests`：**36/36 passed**；`Haa.Wpf.Tests`：**19/19 passed**。
- 独立探针（临时工程，验证后已删除）：`OptionFieldViewModel("play_times", …)` →
  `HelpBadgeText = "挑战次数大于等于 2 时将使用官方连战功能，直到消耗完你所设置的体力补充液。"`，
  `InputItems[0].ShowLabel = false`。
- 视觉探针：`HelpBadge` + 同名标签 + 输入框 + 展开后的 Tooltip 渲染截图确认问号为系统性灰色 `?` 徽标、
  提示文案两行换行正常（与截图中「自动战斗」问号样式一致）。
- 便携版构建与打包校验见第 4 节（本轮已补跑并通过）。

### 4. 便携版构建与打包校验（本轮补跑）

构建脚本：`tools/haa_build.py`（`build` 子命令，纯标准库）；校验脚本：`tools/verify_portable.py`。
dotnet SDK 使用仓库自带 `.tools/dotnet`（系统 `C:\Program Files\dotnet` 无 SDK）。

```powershell
.\.venv\Scripts\python.exe tools\haa_build.py build --version 2.1.2
.\.venv\Scripts\python.exe tools\verify_portable.py --capture-ui "$($PWD.Path)\dist\_ui_capture"
```

- `tools/haa_build.py build`：**成功**
  - 解包 `5,062` 文件 / `335.05 MB` → `dist/HAA`；
  - `HAA-2.1.2-win-x64.zip` `245.56 MB`（sha256 `a73ecc68ff41e8b2…`）；
  - `HAA-resource-v1.0.5.zip` `141.23 MB`（资源版本自动读取 `assets/interface.json` 的 `version`）；
  - `SHA256SUMS.txt` 同步生成。
- `tools/verify_portable.py --capture-ui`：**PASS**
  - `files=5062, unpacked=335.05 MB, zip=245.56 MB`；
  - `STATUS=OK`、`UNHANDLED_EXCEPTIONS=0`、`STARTUP_MS≈1.5s`、`AGENT_LOGGER_MS≈1.1–1.5s`；
  - 15 张截图（新增 `03a_task_queue_combat_normal.png`），目视确认「挑战次数」右侧 `?` 与「选择队伍」「自动战斗」的徽标样式一致。

### 5. 构建过程中顺带修复的两处工具缺陷

| 文件 | 问题 | 修复 |
| --- | --- | --- |
| `tools/verify_portable.py` | 便携版内嵌 Python 在 zh-CN Windows 上 stderr 以 GBK 输出中文日志，`subprocess(..., encoding="utf-8")` 解码失败 → `stderr` 变为 `None` → 第 175 行 `TypeError: argument of type 'NoneType' is not iterable`，校验直接崩在「Agent 导入」阶段。 | 两处 `capture_output` 调用补 `errors="replace"`。 |
| `tools/verify_portable.py` | `--capture-ui` 传相对路径时，`HAA.exe` 的 `cwd` 是临时 stage 目录，截图会写进随后被 `TemporaryDirectory` 清空的目录里，等于没截到。 | 运行结束后打印 `[CAPTURE] N screenshots -> <dir>` 与文件清单，便于确认产物；同时使用**绝对路径**调用。 |
| `src/Haa.Wpf/App.xaml.cs` | `--capture-ui` 原有截图只覆盖「高级设置」展开态的体力作战页，看不到「挑战次数」所处常规表单。 | 在展开高级设置前追加 `03a_task_queue_combat_normal.png`（常规设置表单），随后恢复展开态继续原有流程。 |

### 6. 注意事项

- 该问号依赖 MAH 资源文件（`interface_*.json`），若任务配置语言为 `English / 日本語 / 繁體中文`，
  显示的是对应语种文案，均需先提交上述四语 JSON 才能生效。
- `play_times_input_description` 与 `play_times_description` 目前文案完全相同；由于子标签折叠，
  实际只会显示一次，保留双键是为了兼容其它语言包/上游 MAH 结构。

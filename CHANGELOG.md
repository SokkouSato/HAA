# 更新日志

参考 [Keep a Changelog 1.1.0](https://keepachangelog.com/zh-CN/1.1.0/)和[语义化版本](https://semver.org/lang/zh-CN/)。发布日期采用 UTC。

## [未发布]

<!-- 合并变更时在此补充用户可感知的变化。发版时保留“未发布”模块并更新文末链接。 -->

## [2.2.0-canary.6] - 2026-12-22

资源 `v1.0.10` - [发布说明](https://github.com/SokkouSato/HAA/releases/tag/v2.2.0-canary.6) - [完整包](https://github.com/SokkouSato/HAA/releases/download/v2.2.0-canary.6/HAA-2.2.0-canary.6-win-x64.zip) - [资源包](https://github.com/SokkouSato/HAA/releases/download/v2.2.0-canary.6/HAA-resource-v1.0.10.zip)

### 变更

- 体力药设置改为直接输入「目标补充体力」，自动按小体力、半体力、全体力顺序使用，并在日志中播报剩余体力库存（资源版本相应递增至 `v1.0.10`）。
- 运行日志改为按每次完整任务独立分卡展示，并优化体力作战自定义刷取与多输入框布局体验。
- 统一实时监测与调试清理等小工具详情页风格，清理多余小字说明并统一移除 `·` 符号。

### 移除

- 移除已结束的十周年每日奖励检查选项及相关流程。

> **提示**　建议先备份 `config` 和 `data`，解压到新目录试用。

## [2.2.0-canary.5] - 2026-12-21

资源 `v1.0.9` - [发布说明](https://github.com/SokkouSato/HAA/releases/tag/v2.2.0-canary.5) - [完整包](https://github.com/SokkouSato/HAA/releases/download/v2.2.0-canary.5/HAA-2.2.0-canary.5-win-x64.zip) - [资源包](https://github.com/SokkouSato/HAA/releases/download/v2.2.0-canary.5/HAA-resource-v1.0.9.zip)

### 新增

- 小工具支持按设备、维护和角色分类筛选与搜索，心动角色榜单改为独立窗口打开。
- 心动角色榜单支持直接导出 PNG 图片。

### 移除

- 移除心动角色榜单旧版存档导入和导出。

> **提示**　建议先备份 `config` 和 `data`，解压到新目录试用。

## [2.2.0-canary.4] - 2026-12-21

资源 `v1.0.9` - [发布说明](https://github.com/SokkouSato/HAA/releases/tag/v2.2.0-canary.4) - [完整包](https://github.com/SokkouSato/HAA/releases/download/v2.2.0-canary.4/HAA-2.2.0-canary.4-win-x64.zip) - [资源包](https://github.com/SokkouSato/HAA/releases/download/v2.2.0-canary.4/HAA-resource-v1.0.9.zip)

### 变更

- 参照 MAA 调整「一键长草」界面布局：任务队列与日志区改为圆角线框卡片，顶栏下方增加留白，移除卡片日志行间细线，并将任务行提示改为仅悬停右侧齿轮按钮时显示。

### 修复

- 适配简中、繁中、日文、英文 4 套语言的新手冲刺登录奖励 OK 弹窗与每日登录奖励安全闭环，并补齐错误处理与回环跳转（资源版本相应递增至 `v1.0.9`）。
- 修复编队未就绪时误报解散失败的问题，并增加切入编队过渡等待与空队伍容错。
- 修复返回主页流程因检查与点击竞态（TOCTOU）误点左上角公告横幅的问题。

> **提示**　建议先备份 `config` 和 `data`，解压到新目录试用。

## [2.2.0-canary.3] - 2026-12-21

资源 `v1.0.8` - [发布说明](https://github.com/SokkouSato/HAA/releases/tag/v2.2.0-canary.3) - [完整包](https://github.com/SokkouSato/HAA/releases/download/v2.2.0-canary.3/HAA-2.2.0-canary.3-win-x64.zip) - [资源包](https://github.com/SokkouSato/HAA/releases/download/v2.2.0-canary.3/HAA-resource-v1.0.8.zip)

### 新增

- 新增原生 WPF「心动角色榜单」小工具，随包附带角色目录数据（资源版本相应递增至 `v1.0.8`），支持 `v2` / `v1` 历史数据零错位兼容读取与独立状态持久化。
- 落地 L1 / L2 / L3 三层独立性门禁（CI 架构矩阵校验、WPF 架构守护测试与基础服务隔离测试），防止小工具与主应用之间出现隐式耦合。

### 变更

- 将工具箱重构为左侧可搜索、按需懒加载的宿主壳，各小工具状态改由 `config/tools/` 独立存储，并统一复用设备连接只读模型与连接参数构建服务。

### 修复

- 修复切离实时监测等小工具页面时后台监测未自动停止的问题。
- 修复调试日志保留天数在设置页与清理小工具之间不同步的问题，并将调试文件清理改为异步执行以避免界面卡顿。

> **提示**　建议先备份 `config` 和 `data`，解压到新目录试用。

## [2.2.0-canary.2] - 2026-12-20

资源 `v1.0.7` - [发布说明](https://github.com/SokkouSato/HAA/releases/tag/v2.2.0-canary.2)

### 变更

- 现在运行日志在缩略图被淘汰后会同步清理界面引用并保留占位提示，同时在日志积压时对挂起的预览帧施加背压，避免持续运行时的内存增长。
- 现在存在待安装的软件全量更新时，会延后独立的资源热更新下载并记录提示；待软件更新完成后再按需提醒。
- 更新随包公告文案，移除已过时的编队提示，资源版本相应递增至 `v1.0.7`。

### 修复

- 修复已有实例运行时通过 `--autorun` 触发定时任务无法正确唤醒主实例的问题，新增命名管道 IPC 转发，并支持迟到唤醒补跑与触发去重。
- 增强资源更新器的崩溃安全标记与全量未受管资产冲突检查，中断重启时可自动回滚并清理残留临时文件。
- 修复配置保存并发竞态，改为主线程不可变快照写入，并在写入失败时在主窗口顶部显示错误横幅与重试按钮，防止未保存状态丢失。

> **提示**　建议先备份 `config` 和 `data`，解压到新目录试用。

## [2.2.0-canary.1] - 2026-12-19

资源 `v1.0.6` - [发布说明](https://github.com/SokkouSato/HAA/releases/tag/v2.2.0-canary.1)

### 新增

- 现在任务模板暂时缺失时，运行时会提示并跳过，保留队列中已改名或复制的任务及选项，模板恢复后可继续使用。
- 现在资源更新支持暂存、重启和失败回滚。若更新包与本地自有资源文件冲突，安装会中止并提示。

### 变更

- 现在配队目录使用延迟加载，图标使用预生成索引，并减少了运行日志的无用截图保留。
- 现在更新包下载后会校验摘要。更新器不支持资源回滚时，请先更新软件。
- 现在可以通过任务能力配置控制哪些任务提供战斗脚本和配队选项。

### 修复

- 修复配置写入失败后可能丢失待保存状态的问题。
- 修复助战评分公式在桌面预览与实际运行中计算规则不一致的问题。
- 修正定时任务的唤醒注册、自启、关闭清理流程。

> **提示**　建议先备份 `config` 和 `data`，解压到新目录试用。

## [2.1.3] - 2026-12-09

资源 `v1.0.5` - [发布说明](https://github.com/SokkouSato/HAA/releases/tag/v2.1.3)

### 新增

- 现在「挑战次数」增加了问号提示。

### 变更

- 现在配队页面的工会图标为黑色。

### 修复

- 修复开发者在 Windows 上校验便携包时可能遇到的 UTF-8 解码错误。

> **提示**　此版与 2.1.2 的资源版本号相同，需要本版完整内容时，请下载 2.1.3 完整包。

## [2.1.2] - 2026-12-09

资源 `v1.0.5` - [发布说明](https://github.com/SokkouSato/HAA/releases/tag/v2.1.2)

### 变更

- 现在更新时可以复用已下载的包。

### 修复

- 修复更新器要求提供 `HAA.dll`，导致软件更新无法完成的问题。
- 现在进入金币地城时，如果实际页面与目标不符，会报告错误并中止本次操作。

## [2.1.1] - 2026-12-09

资源 `v1.0.4` - [发布说明](https://github.com/SokkouSato/HAA/releases/tag/v2.1.1)

### 修复

- 修复助战列表变化后仍按旧位置点击，导致选错助战的问题。
- 修复金币地城作战流程可能卡住的问题。

## [2.1.0] - 2026-12-09

资源 `v1.0.3` - [发布说明](https://github.com/SokkouSato/HAA/releases/tag/v2.1.0)

以下变化面向从 2.0.0 升级的正式版用户。

### 新增

- 现在更新设置中可以选择正式版、公测版或金丝雀版通道。

### 变更

- 现在任务设置中的「选择队伍」显示在配队方案上方。
- 现在查看详细日志时，会保留翻阅的历史内容。
- 更新了应用图标，同步上游 MAH 2.1.0 和配套资源。

### 修复

- 现在助战页面选队时会等待弹窗出现再识别队伍编号，修复误读角色卡上的数字的问题。
- 修复前排留空或使用第 5、6 位替补时可能发生的错位和误选。

## [2.1.0-canary.1] - 2026-12-09

资源 `v1.0.2` - [发布说明](https://github.com/SokkouSato/HAA/releases/tag/v2.1.0-canary.1)

### 新增

- 正式版、公测版和金丝雀版更新通道。

### 变更

- 改善翻阅详细运行日志时的滚动体验，更新应用图标并同步上游 MAH 2.1.0。

### 修复

- 修复使用替补位编队时可能报错的问题。

## [2.0.0] - 2026-12-09

资源 `v1.0.1` - [发布说明](https://github.com/SokkouSato/HAA/releases/tag/v2.0.0)

### 新增

- 现在可以从 GitHub 分别检查软件和游戏自动化资源更新。

### 变更

- 现在 Toast 通知将根据重要程度调整显示时间。

### 修复

- 现在战斗前体力补给失败时会返回主页。

[未发布]: https://github.com/SokkouSato/HAA/compare/v2.2.0-canary.6...main
[2.2.0-canary.6]: https://github.com/SokkouSato/HAA/compare/v2.2.0-canary.5...v2.2.0-canary.6
[2.2.0-canary.5]: https://github.com/SokkouSato/HAA/compare/v2.2.0-canary.4...v2.2.0-canary.5
[2.2.0-canary.4]: https://github.com/SokkouSato/HAA/compare/v2.2.0-canary.3...v2.2.0-canary.4
[2.2.0-canary.3]: https://github.com/SokkouSato/HAA/compare/v2.2.0-canary.2...v2.2.0-canary.3
[2.2.0-canary.2]: https://github.com/SokkouSato/HAA/compare/v2.2.0-canary.1...v2.2.0-canary.2
[2.2.0-canary.1]: https://github.com/SokkouSato/HAA/compare/v2.1.3...v2.2.0-canary.1
[2.1.3]: https://github.com/SokkouSato/HAA/compare/v2.1.2...v2.1.3
[2.1.2]: https://github.com/SokkouSato/HAA/compare/v2.1.1...v2.1.2
[2.1.1]: https://github.com/SokkouSato/HAA/compare/v2.1.0...v2.1.1
[2.1.0]: https://github.com/SokkouSato/HAA/compare/v2.0.0...v2.1.0
[2.1.0-canary.1]: https://github.com/SokkouSato/HAA/compare/v2.0.0...v2.1.0-canary.1
[2.0.0]: https://github.com/SokkouSato/HAA/releases/tag/v2.0.0

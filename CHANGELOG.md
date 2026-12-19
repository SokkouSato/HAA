# 更新日志

参考 [Keep a Changelog 1.1.0](https://keepachangelog.com/zh-CN/1.1.0/)和[语义化版本](https://semver.org/lang/zh-CN/)。发布日期采用 UTC。

## [未发布]

<!-- 合并变更时在此补充用户可感知的变化。发版时保留“未发布”模块并更新文末链接。 -->

## [2.2.0-canary.1] - 2026-12-19

金丝雀预发布版 · 资源 `v1.0.6` · [下载与发布说明](https://github.com/SokkouSato/HAA/releases/tag/v2.2.0-canary.1)

### 新增

- 任务模板暂时缺失时，保留队列中已改名或复制的任务及选项。运行时会提示并跳过，模板恢复后可继续使用。
- 独立资源更新支持暂存、重启安装和首次加载失败回滚。若更新包与本地自有资源文件冲突，安装会中止并提示路径。

### 变更

- 配队目录延迟加载，图标使用预生成索引。运行日志减少无用截图保留。
- 更新包下载后校验摘要。更新器不支持资源回滚时，请先更新软件。
- 可通过任务能力配置控制哪些任务提供战斗脚本和配队选项。

### 修复

- 修复配置写入失败后可能丢失待保存状态的问题。
- 统一助战评分公式在桌面预览与实际运行中的计算规则。
- 修正定时任务的唤醒注册、自动启动与关闭清理流程。

> **试用提示**　先备份 `config` 和 `data`，建议解压到新目录试用。重点验证队列恢复、配队筛选和重启更新。需要稳定版时使用 [2.1.3](https://github.com/SokkouSato/HAA/releases/tag/v2.1.3) 和原配置备份。

## [2.1.3] - 2026-12-09

资源 `v1.0.5` · [下载与发布说明](https://github.com/SokkouSato/HAA/releases/tag/v2.1.3)

### 新增

- 「挑战次数」增加问号提示，说明设置为 2 次及以上时会使用游戏的连战功能，以及体力补充液的消耗规则。简中、繁中、英文和日文均已更新。

### 变更

- 配队页面的社区图标改为黑色。

### 修复

- 修复开发者在 Windows 上校验便携包时可能遇到的 UTF-8 解码错误。

> **升级提示**　此版与 2.1.2 的资源版本号相同，需要本版完整内容时，请使用 2.1.3 完整便携包。

## [2.1.2] - 2026-12-09

资源 `v1.0.5` · [下载与发布说明](https://github.com/SokkouSato/HAA/releases/tag/v2.1.2)

### 变更

- 更新时可以复用已下载的包。

### 修复

- 修复更新器要求提供 `HAA.dll`，导致软件更新无法完成的问题。
- 现在进入金币地城时，如果实际页面与目标不符，会报告错误并中止本次操作。

## [2.1.1] - 2026-12-09

资源 `v1.0.4` · [下载与发布说明](https://github.com/SokkouSato/HAA/releases/tag/v2.1.1)

### 修复

- 修复助战列表变化后仍按旧位置点击，导致选错助战的问题。
- 修复金币地城作战流程可能卡住的问题。

## [2.1.0] - 2026-12-09

资源 `v1.0.3` · [下载与发布说明](https://github.com/SokkouSato/HAA/releases/tag/v2.1.0)

以下变化面向从 2.0.0 升级的正式版用户。

### 新增

- 更新设置中可以选择正式版、公测版或金丝雀版通道。

### 变更

- 队伍选择移至配队方案上方。
- 查看详细日志时，会保留翻阅的历史内容。
- 更新应用图标，同步上游 MAH 2.1.0 和配套资源。

### 修复

- 现在助战页面选队时会等待弹窗出现再识别队伍编号，避免误读角色卡上的数字。
- 修复前排留空或使用第 5、6 位替补时可能发生的错位和误选。

## [2.1.0-canary.1] - 2026-12-09

资源 `v1.0.2` · [下载与发布说明](https://github.com/SokkouSato/HAA/releases/tag/v2.1.0-canary.1)

### 新增

- 正式版、公测版和金丝雀版更新通道。

### 变更

- 改善翻阅详细运行日志时的滚动体验，更新应用图标并同步上游 MAH 2.1.0。

### 修复

- 修复使用替补位编队时可能报错的问题。

## [2.0.0] - 2026-12-09

资源 `v1.0.1` · [下载与发布说明](https://github.com/SokkouSato/HAA/releases/tag/v2.0.0)

### 新增

- 支持从 GitHub 分别检查软件和游戏自动化资源更新。

### 变更

- 根据消息的重要程度调整提示的显示方式和停留时间。

### 修复

- 修复战斗前体力补给失败时的流程处理，现在会返回主页。

[未发布]: https://github.com/SokkouSato/HAA/compare/v2.2.0-canary.1...main
[2.2.0-canary.1]: https://github.com/SokkouSato/HAA/compare/v2.1.3...v2.2.0-canary.1
[2.1.3]: https://github.com/SokkouSato/HAA/compare/v2.1.2...v2.1.3
[2.1.2]: https://github.com/SokkouSato/HAA/compare/v2.1.1...v2.1.2
[2.1.1]: https://github.com/SokkouSato/HAA/compare/v2.1.0...v2.1.1
[2.1.0]: https://github.com/SokkouSato/HAA/compare/v2.0.0...v2.1.0
[2.1.0-canary.1]: https://github.com/SokkouSato/HAA/compare/v2.0.0...v2.1.0-canary.1
[2.0.0]: https://github.com/SokkouSato/HAA/releases/tag/v2.0.0

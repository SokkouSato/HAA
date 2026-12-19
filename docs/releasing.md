# HAA 发版规范

适用于 Windows x64 便携版和同一条 GitHub Release 中的资源包。只发布已验收的同一提交和原始产物。稳定版面向日常使用，Canary 面向自愿参与验证的用户。

## 版本和通道

| 用途 | 构建版本示例 | 标签示例 | GitHub 发布设置 |
|---|---|---|---|
| 金丝雀版 | `2.2.0-canary.1` | `v2.2.0-canary.1` | Pre-release，关闭 Latest |
| 公测版 | `2.2.0-beta.1` | `v2.2.0-beta.1` | Pre-release，关闭 Latest |
| 正式版 | `2.2.0` | `v2.2.0` | 正式发布，确认 Latest |
| 兼容修复 | `2.2.1` | `v2.2.1` | 正式发布，确认 Latest |

- 兼容修复升补丁号，兼容功能升次版本，破坏公开配置、分享码或接口兼容性升主版本并提供迁移说明。软件版本参考 [SemVer](https://semver.org/lang/zh-CN/)。同一数字版本下客户端按 Canary、公测、正式依次提高优先级，预发布排序采用 HAA 规则。
- 资源独立编号 `vA.B.C`，构建时依据已发布资源内容清单决定是否升号。文案、模型、删改文件也算变化。同一资源号应对应同一份内容。跨通道发布也要核对。若维护旧稳定版的热修分支，使用该稳定版基线并核对所有通道已占用的资源版本。
- 标题统一写作 `HAA v<版本>`。标签对应实际打包提交，发布后保留文件、标签和版本号。发现错误应发布修订版。历史上 2.1.2 和 2.1.3 复用资源 v1.0.5，核验这两版请同时指定软件标签。

## 维护变更记录

按照 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/) 在 [CHANGELOG.md](../CHANGELOG.md) 顶部维护「未发布」。按需分为新增、变更、弃用、移除、修复和安全。描述用户场景、行为变化和必须执行的操作。发版时填写 UTC 日期 `YYYY-MM-DD`、资源号、下载链接和版本比较链接，保留新的未发布区。正式版覆盖自上个正式版以来的变化。撤回版本保留记录，标记 `[YANKED]` 并说明替代版。

## 构建与验收

准备 .NET 10 SDK、Python 3.12 虚拟环境、MaaFramework 和本地依赖缓存，运行 Windows CI。普通开发使用 `build --mode smoke --output dist/smoke/HAA`，试构建不得上传。正式与预发布均使用 release 模式。以下示例中的版本、提交和期望资源号随发行调整。

```powershell
$python = '.\.venv\Scripts\python.exe'
$v = '2.2.0-canary.1'
$r = 'v1.0.6'
$out = "dist/candidates/$v"
$commit = git rev-parse HEAD
if ($LASTEXITCODE -ne 0) { throw '读取提交失败' }
$changed = git status --porcelain
if ($LASTEXITCODE -ne 0 -or $changed -or (Test-Path -LiteralPath $out)) { throw '需要干净工作树和新目录' }
& $python tools/haa_build.py test-all
if ($LASTEXITCODE -ne 0) { throw '测试失败' }
& $python tools/haa_build.py build --mode release --version $v --output "$out/HAA"
if ($LASTEXITCODE -ne 0) { throw '构建失败' }
& $python tools/verify_portable.py --candidate-version $v --dist-dir $out --expected-resource-version $r
if ($LASTEXITCODE -ne 0) { throw '验收失败' }
```

- 核对 EXE 版本与源提交、完整包和独立资源包内容、校验和、启动与更新。验证程序从候选 ZIP 单独解压。发布验收禁止 `--allow-dirty` 和 `--skip-runtime`。
- 从上一稳定版检查升级、用户配置保留、任务恢复、资源冲突及失败回滚。核对正式通道不会收到预发布版。标注未覆盖的设备和环境。
- 在通过验收的提交上打标签。创建 Draft 并上传 `HAA-<版本>-win-x64.zip`、`HAA-resource-vA.B.C.zip`、`SHA256SUMS.txt`。不附加其他 ZIP，客户端按名称选择附件。核验摘要、目标提交、预发布与 Latest 设置后再发布。
- 发布后检查远端下载文件、通道和摘要，按标签单独归档。确认正式附件与本地制品一致，再从对应完整包的干净解压目录更新基线，单独提交供后续使用，不移动已发标签。

```powershell
Expand-Archive -LiteralPath "$out/HAA-$v-win-x64.zip" -DestinationPath "$out/confirmed" -ErrorAction Stop
& $python tools/haa_build.py record-baseline --software-version $v --dist-assets "$out/confirmed/HAA/assets" --git-commit $commit
if ($LASTEXITCODE -ne 0) { throw '记录基线失败' }
git diff -- tools/release_baseline.json
```

## 发布正文模板

```markdown
**正式版 / 金丝雀预发布版** · Windows x64 · 资源 vA.B.C

本版适用人群、升级收益及预发布风险。

### 新增
- 说明用户能做什么。

### 修复
- 在什么情况下出现什么问题，升级后怎样处理。

### 升级与下载
- 完整包已包含资源。关闭旧版，备份 config 和 data，解压到新目录后复制个人配置和方案。
- 资源包供兼容客户端使用。核对 SHA256SUMS.txt。
- 补充兼容范围、已知问题、回退方法及测试反馈入口。

[完整变更](https://github.com/SokkouSato/HAA/blob/main/CHANGELOG.md) · [反馈问题](https://github.com/SokkouSato/HAA/issues)
```

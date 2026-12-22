# HAA 发版规范

发布说明中的分隔符统一使用半角连字符 `-`，两侧各留一个空格。

## 版本和通道

| 用途 | 构建版本示例 | 标签示例 | GitHub 发布设置 |
|---|---|---|---|
| 金丝雀版 | `2.2.0-canary.1` | `v2.2.0-canary.1` | Pre-release，关闭 Latest |
| 公测版 | `2.2.0-beta.1` | `v2.2.0-beta.1` | Pre-release，关闭 Latest |
| 正式版 | `2.2.0` | `v2.2.0` | 正式发布，设为 Latest |
| 正式版修复 | `2.2.1` | `v2.2.1` | 正式发布，设为 Latest |

- 兼容修复升补丁号，兼容功能升次版本，破坏公开配置、分享码或接口兼容性升主版本并进行迁移说明。软件版本参考 [SemVer](https://semver.org/lang/zh-CN/)。同一数字版本下客户端按 Canary、公测、正式依次提高优先级，预发布排序采用 HAA 规则。
- 资源独立编号 `vA.B.C`，构建时依据已发布资源内容清单决定是否升号。文案、模型、删改文件也算变化。同一资源号应对应同一份内容。跨通道发布也要核对。若维护旧稳定版的热修分支，使用该稳定版基线并核对所有通道已占用的资源版本。
- 标题统一写作 `HAA v<版本>`。标签对应实际打包提交，发布后保留文件、标签和版本号。发现错误应发布修订版。历史上 2.1.2 和 2.1.3 复用资源 v1.0.5。

## 维护变更记录

按照 [Keep a Changelog](https://keepachangelog.com/zh-CN/1.1.0/) 在 [CHANGELOG.md](../CHANGELOG.md) 顶部维护「未发布」。按需分为新增、变更、弃用、移除、修复和安全。发版时填写 UTC 日期 `YYYY-MM-DD`、资源号、下载链接和版本比较链接，保留新的未发布区。正式版覆盖自上个正式版以来的变化。撤回版本保留记录，标记 `[YANKED]` 并说明。

## 推荐：通过 GitHub Actions `release.yml` 云端编译发版（零本地构建产物）

自 `2.2.0-canary.4` 后，编译、测试、打包与验收统一交由 GitHub Actions [`release.yml`](../.github/workflows/release.yml) 在 `windows-latest` runner 上完成，本地不再执行 `.NET` 编译或保留 `dist/` 构建产物。

### 触发方式

1. **手动触发（`workflow_dispatch`）**：在 GitHub Actions 页面选择 **Cloud Release**，填写：
   - `version`（必填）：目标版本号，不含前导 `v`（例如 `2.2.0-canary.6` 或 `2.2.0`）。
   - `channel`（必选）：`canary` / `beta` / `stable`（必须与版本号后缀一致；前两者自动设 `prerelease=true`、`make_latest=false`，`stable` 自动设 `make_latest=true`）。
   - `verify_only`（可选，默认 `false`）：仅在云端完成测试、构建与验收，不发布 Release，也不更新基线。
   - `release_notes`（可选）：自定义 Markdown 发布说明；留空时使用默认简洁正文。
   - `auto_commit_baseline`（可选，默认 `true`）：手动发版成功后在 `main` 分支单独提交 `tools/release_baseline.json`（标签触发时始终尝试回写；绝不移动已发标签；若因分支保护无法直推，从 Artifact 手动提交）。
2. **标签触发（`push.tags: v*`）**：在已完成 `CHANGELOG.md` 的提交上创建并推送附注标签（如 `git tag -a v2.2.0-canary.6 -m "HAA v2.2.0-canary.6" && git push origin v2.2.0-canary.6`）。流水线自动去除前缀 `v` 得到版本号，按后缀识别通道（`-canary` / `-beta` 为 Pre-release，其余为 Latest）。

### 流水线自动执行内容

1. 校验检出干净且 `assets/data/tools/heartpick_catalog.json` 保持 LF 行尾、版本号格式合法、与通道一致、严格大于 `tools/release_baseline.json` 的软件版本，且若同名标签已存在必须指向当前提交。
2. 安装 `.NET 10`（`10.0.x`）与 `Python 3.12`（`.venv` + `src/agent/requirements.txt` + `MaaFw` + `pytest` + `PyYAML` + `Pillow`），准备 `.tools/dotnet` 与 `.tools/nuget` 缓存并恢复离线发布依赖。
3. 运行 `tools/check_fr_dp_matrix.py` 架构门禁与完整 `tools/haa_build.py test-all`。
4. 执行 `tools/haa_build.py build --mode release --version <ver> --output dist/HAA`，读取实际资源版本 `r`，并执行 `tools/verify_portable.py` 及实机 PE 版本校验。
5. 由已验证完整包生成 `release_baseline.json`，将 3 个附件（`release-assets`，保留 1 天）与基线文件（`release-baseline-<ver>`，保留 30 天）传给发布任务（`verify_only=true` 时到此结束）。
6. 发布任务再次校验 `main` 上的 `tools/release_baseline.json` 未变更、标签指向一致且 Release 尚不存在，校验 `SHA256SUMS.txt` 后先创建 Draft Release 上传且仅上传 3 个附件（`HAA-<ver>-win-x64.zip`、`HAA-resource-<r>.zip`、`SHA256SUMS.txt`），逐一核对服务端 `sha256` 摘要无误后再正式公开。
7. 若发布提交位于 `main` 上且允许回写基线（标签触发或 `auto_commit_baseline=true`），以独立提交更新 `tools/release_baseline.json`（不移动已发标签）。

### 回滚与补救

- 若发布后发现问题，**不删除、不覆盖、不移动**已有标签与资产，应按规范发布新的修订版本（或撤回记录并在 `CHANGELOG.md` 标记 `[YANKED]`）。
- 若 `auto_commit_baseline` 因分支保护或并发推送未自动落库，从对应 Run 的 `release-baseline-<ver>` Artifact 下载 `release_baseline.json`，通过独立提交/PR 更新 `tools/release_baseline.json`。

## 构建与验收（规范与手动参考）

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
**Stable / Canary** - Windows x64 - 资源 vA.B.C

本版适用人群、升级收益及预发布风险。

### 新增
- 说明用户能做什么。例如，现在可以使用自动助战功能。

### 修复
- 在什么情况下出现什么问题，升级后怎样处理。

### 下载
- 列出完整包和资源包的文件名，并说明升级前需要备份的内容。

[完整变更](https://github.com/SokkouSato/HAA/blob/main/CHANGELOG.md) - [反馈问题](https://github.com/SokkouSato/HAA/issues)
```

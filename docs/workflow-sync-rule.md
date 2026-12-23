# 重大更新工作流同步规范

每当仓库发生重大更新时，在提交推送与云端发版前，必须检查并同步更新 GitHub Actions 工作流文件，确保云端构建、测试、验收与发版链路完整覆盖新能力。

## 触发范围

以下任一变更均视为重大更新：

- 新增或变更原生模块、编译参数或运行库产物
- 新增、替换或调整模型资产及其拉取、打包与校验脚本
- 变更资源格式、目录结构、索引文件或便携包必备文件清单
- 新增或变更架构门禁、静态检查脚本或发布基线校验逻辑
- 新增或调整 `tools/haa_build.py` 构建/打包开关或环境变量
- 新增或变更核心测试集、隔离测试策略或验收步骤
- 新增或变更性能遥测门禁、回归阈值或关键快扫链路

## 必检文件

1. `.github/workflows/ci.yml`
2. `.github/workflows/release.yml`
3. `.github/workflows/exp-release.yml`
4. `tools/check_workflow_coverage.py`

## 性能遥测门禁

- `.github/workflows/exp-release.yml` 在单元测试完成后执行 `Run Agent-Friendly perf telemetry gate`：在已就绪的 `haa_ocr_tiny.dll` 与 `rec_v6_tiny.f16.bin` 环境下，通过 `select_support` / `support_fast_scan` 对合成 3 卡助战页连续扫描 10 次并写入 `HAA_PERF_TRACE`（`.tools/perf_trace.jsonl`）。
- 随后调用 `tools/perf_diagnose.py .tools/perf_trace.jsonl --max-p50-ms 35 --max-fallback-rate 0.0` 校验推理解析延迟（P50 不超过 35 ms）与零回退（`fallback_rate == 0.0`），将 JSON 诊断摘要追加至 `GITHUB_STEP_SUMMARY` 并清理临时 trace 文件。
- `tools/check_workflow_coverage.py` 中的 `perf_diagnose_gate` 校验项确保 `exp-release.yml` 始终包含 `perf_diagnose.py` 与 `HAA_PERF_TRACE`。

## 执行步骤

1. 更新受影响的工作流步骤、输入参数、环境变量、产物验收断言与依赖安装。
2. 同步更新 `tools/check_workflow_coverage.py` 的覆盖清单，使新能力纳入自动化门禁。
3. 执行检查确认退出码为 0：
   ```text
   python tools/check_workflow_coverage.py
   ```
4. 禁止在本地执行 `.NET` 编译或打包来替代云端验证；所有编译、测试、打包与验收均通过 GitHub Actions 完成。

# 重大更新同步工作流规则

当仓库发生以下任一重大更新时，提交推送与发版前必须同步检查并更新工作流配置：

- 新增或变更原生模块、编译选项或产物
- 新增、替换或调整模型资产与拉取/打包脚本
- 变更资源格式、目录结构、索引文件或便携包必备文件
- 新增或变更架构门禁、校验脚本或发布基线检查
- 新增或调整构建/打包参数或环境变量
- 新增或变更核心测试集与验收流程

必检与同步清单：

- `.github/workflows/ci.yml`
- `.github/workflows/release.yml`
- `.github/workflows/exp-release.yml`
- `tools/check_workflow_coverage.py`

提交前必须运行 `tools/check_workflow_coverage.py` 并确认退出码为 0。详细说明见 `docs/workflow-sync-rule.md`。

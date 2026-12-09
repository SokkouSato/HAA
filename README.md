<div align="center">

<img alt="HAA Logo" src="./assets/icon.png" width="160" height="160" />

# HAA

<div>
    <img alt="C# .NET 10" src="https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet">
    <img alt="Platform" src="https://img.shields.io/badge/platform-Windows%20x64-0078D6">
    <img alt="MaaFramework" src="https://img.shields.io/badge/core-MaaFramework%20v6-F0A020">
</div>

<br>

**HAA (Housamo Assistant)** —— 面向《东京放课后召唤师（Housamo）》的原生轻量化桌面小助手。

基于 [MaaFramework](https://github.com/MaaXYZ/MaaFramework) 图像识别与自动化框架，界面设计致敬 [MAA](https://github.com/MaaAssistantArknights/MaaAssistantArknights)，一键完成日常长草。

</div>

## 下载与安装

1. 前往 [Releases](https://github.com/SokkouSato/HAA/releases) 下载最新 `HAA-*-win-x64.zip` 便携包。
2. 解压至无中文特殊权限限制的目录，双击 `HAA.exe` 即可运行（内置独立运行环境，无需额外安装 .NET 或 Python）。
3. 支持的模拟器：雷电、MuMu 12、蓝叠、夜神、逍遥、AVD / ModAVD、Androws 及通用 ADB（支持 32/64 位安卓模拟器）。

## 亮点功能

- **一键日常长草**：启动游戏、地城作战、体力作战、周常进度检查、领取奖励与完成后动作（关闭模拟器 / 执行程序 / 切配置 / 关机）。
- **可视化战斗配队**：6 槽位角色与 AR 卡选配、助战位切换、作战脚本编辑，支持 `.json` 与分享码导入导出。
- **灵活助战筛选**：1～12 级属性检索、信息1/信息2 自动切换、普通条件与自定义逻辑/正则筛选、自定义公式评分排序与多种兜底策略。
- **多模拟器增强与触控**：接入雷电、MuMu 12、AVD / ModAVD、Androws 原生增强通道，支持 MaaTouch / MiniTouch / ADB Shell / 增强触控及 GPU 推理后端。
- **定时执行与系统托盘**：8 槽位每日定时任务、强制定时与系统唤醒、托盘常驻/最小化隐藏、浅色/深色主题与自定义主题色。

## 快速开始

1. 打开 **设置 / 连接设置**，点击「自动检测」识别运行中的模拟器，点击「测试连接」确认正常。
2. 在 **战斗配队** 中配置常用阵容与助战规则并保存（请仅选择账号已拥有的角色）。
3. 回到 **一键长草** 勾选日常任务，点击 **Link Start!** 即可开始运行。

## 本地构建

```powershell
# 运行全部 C# 与 Python 测试
.\.venv\Scripts\python.exe .\tools\haa_build.py test-all

# 打包绿色便携版（输出至 dist/HAA）
.\.venv\Scripts\python.exe .\tools\haa_build.py build
```

## 鸣谢

- [MaaFramework](https://github.com/MaaXYZ/MaaFramework) — 核心图像识别与跨进程自动化框架
- [MAA (MaaAssistantArknights)](https://github.com/MaaAssistantArknights/MaaAssistantArknights) — 桌面端 UI/UX 设计参考
- [HandyControls](https://github.com/ghost1372/HandyControls) & [gong-wpf-dragdrop](https://github.com/punker76/gong-wpf-dragdrop) — WPF 控件与拖拽支持

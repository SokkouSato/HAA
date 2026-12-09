<div align="center">

<img alt="HAA Logo" src="./assets/icon.png" width="160" height="160" />

# HAA

<div>
    <img alt="C# .NET 10" src="https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet">
    <img alt="Platform" src="https://img.shields.io/badge/platform-Windows%20x64-0078D6">
    <img alt="MaaFramework" src="https://img.shields.io/badge/core-MaaFramework%20v6-F0A020">
    <img alt="License: GPL-3.0" src="https://img.shields.io/badge/license-GPL--3.0-blue">
</div>

<br>

**HAA (HAA Housamo Assistant)** —— 面向《东京放课后召唤师》的原生轻量化桌面小助手。

基于 [MaaFramework](https://github.com/MaaXYZ/MaaFramework) 和 [MAH](https://github.com/Quartewe/MAH) 二次开发，一键完成日常长草。现仅支持Windows x64平台。

</div>

## 下载

1. 前往 [Releases](https://github.com/SokkouSato/HAA/releases) 下载最新 `HAA-*-win-x64.zip` 便携包。
2. 解压至无中文特殊权限限制的目录，双击 `HAA.exe` 即可运行。
3. 支持雷电、MuMu 12、蓝叠、夜神、逍遥、AVD / ModAVD、Androws等模拟器。

## 亮点

- 一键日常长草：启动游戏、地城作战、体力作战、周常进度检查、领取奖励与完成后动作（关闭模拟器 / 执行程序 / 切配置 / 关机）。
- 战斗配队：6 槽位角色与 AR 卡选配、助战位切换、作战脚本编辑，支持 `.json` 与分享码导入导出。
- 助战筛选：1～12 级属性检索、信息1/信息2 自动切换、普通条件与自定义逻辑/正则筛选、自定义公式评分排序与多种策略。
- 模拟器增强：接入雷电、MuMu 12、AVD / ModAVD、Androws 原生增强通道，支持 MaaTouch / MiniTouch / ADB Shell / 增强触控及 GPU 推理后端。
- 定时执行：强制定时、系统唤醒、托盘常驻/最小化隐藏。

## 快速开始

1. 打开 **设置 / 连接设置**，点击「自动检测」识别运行中的模拟器，点击「测试连接」确认正常。
2. 在 **战斗配队** 中配置常用阵容与助战规则并保存。
3. 回到 **一键长草** 勾选日常任务，点击 **Link Start!** 即可开始运行。

## 本地构建

```powershell
# 运行全部 C# 与 Python 测试
.\.venv\Scripts\python.exe .\tools\haa_build.py test-all

# 打包便携版（输出至 dist/HAA）
.\.venv\Scripts\python.exe .\tools\haa_build.py build
```

## 鸣谢

- [MaaFramework](https://github.com/MaaXYZ/MaaFramework) — 图像识别自动化框架
- [MAA (MaaAssistantArknights)](https://github.com/MaaAssistantArknights/MaaAssistantArknights) — UI/UX 设计参考
- [HandyControls](https://github.com/ghost1372/HandyControls) & [gong-wpf-dragdrop](https://github.com/punker76/gong-wpf-dragdrop) — WPF 控件支持
- [MAH](https://github.com/Quartewe/MAH) - 基于上游仓库二次开发
- [苦咖喱 (@bitteracurry)](https://x.com/bitteracurry) — 应用图标原画作者（授权截取头像作为项目图标）

## 开源协议

本项目源代码采用 [GNU General Public License v3.0](./LICENSE) 开源。

**图标授权声明**：本项目应用图标（`assets/icon.png`、`src/Haa.Wpf/Assets/haa.png`、`src/Haa.Wpf/Assets/haa.ico`）截取自画师 [苦咖喱 (@bitteracurry)](https://x.com/bitteracurry) 的同人作品，版权归原画师所有，**不适用 GPL-3.0 协议**。画师仅授权本项目截取图片部分区域作为图标使用，**严禁二次修改、拆分、再授权给他人或用于任何商业用途**。Fork 或二次分发时请自行替换图标。

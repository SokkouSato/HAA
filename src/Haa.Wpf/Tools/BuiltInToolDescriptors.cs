using Haa.Wpf.ViewModels.Tools;

namespace Haa.Wpf.Tools;

/// <summary>
/// Declarative registry of the built-in toolbox tools.
/// </summary>
public static class BuiltInToolDescriptors
{
    public static IReadOnlyList<ToolDescriptor> Create() =>
    [
        new ToolDescriptor(
            Id: LiveMonitorToolViewModel.BuiltInToolId,
            Title: "实时监测",
            Category: "设备",
            Description: "实时预览设备画面、调节监测帧率并保存截图。",
            Keywords: ["监测", "截图", "实时", "画面", "fps", "monitor", "screenshot", "adb"],
            Capabilities: ToolCapabilities.DeviceRead | ToolCapabilities.DeviceSession | ToolCapabilities.Dialogs,
            Factory: ctx => new LiveMonitorToolViewModel(ctx)),
        new ToolDescriptor(
            Id: DebugCleanupToolViewModel.BuiltInToolId,
            Title: "调试清理",
            Category: "维护",
            Description: "按临时参数清理调试图与日志，或更新默认清理策略。",
            Keywords: ["调试", "清理", "日志", "图片", "debug", "cleanup", "retention"],
            Capabilities: ToolCapabilities.DebugPolicy | ToolCapabilities.Dialogs,
            Factory: ctx => new DebugCleanupToolViewModel(ctx)),
        new ToolDescriptor(
            Id: HeartpickToolViewModel.BuiltInToolId,
            Title: "心动角色榜单",
            Category: "角色",
            Description: "离线比较角色偏好，生成拟合分与名次区间榜单并导出图片。",
            Keywords: ["心动", "角色", "榜单", "排序", "偏好", "heartpick", "ranking"],
            Capabilities: ToolCapabilities.CharacterCatalog | ToolCapabilities.ToolStatePersistence | ToolCapabilities.Dialogs,
            Factory: ctx => new HeartpickToolViewModel(ctx),
            OpensInWindow: true),
    ];
}

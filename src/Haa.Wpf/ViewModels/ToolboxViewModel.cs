using System.Collections.ObjectModel;
using Haa.Wpf.Infrastructure;
using Haa.Wpf.Tools;
using Haa.Wpf.ViewModels.Tools;

namespace Haa.Wpf.ViewModels;

/// <summary>
/// Slim host shell for Tab 3 ("小工具"):
/// manages declarative tool descriptors, search filtering, lazy tool instantiation,
/// tool switching, and host-tab activation/deactivation lifecycle.
/// </summary>
public sealed class ToolboxViewModel : ObservableObject, IDisposable
{
    private readonly ToolHostContext _context;
    private readonly Dictionary<string, IToolboxTool> _instances = new(StringComparer.Ordinal);

    private string _searchText = "";
    private ToolDescriptor? _selectedDescriptor;
    private IToolboxTool? _currentTool;
    private bool _isHostTabActive;
    private bool _disposed;

    public IReadOnlyList<ToolDescriptor> Descriptors { get; }
    public ObservableCollection<ToolDescriptor> FilteredDescriptors { get; } = [];

    public ToolboxViewModel(ToolHostContext context, IReadOnlyList<ToolDescriptor>? descriptors = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        var list = (descriptors ?? CreateBuiltInDescriptors()).ToList();

        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var descriptor in list)
        {
            ArgumentNullException.ThrowIfNull(descriptor);
            if (string.IsNullOrWhiteSpace(descriptor.Id))
                throw new ArgumentException("ToolDescriptor.Id must not be empty.", nameof(descriptors));
            if (!seenIds.Add(descriptor.Id))
                throw new ArgumentException($"Duplicate ToolDescriptor.Id '{descriptor.Id}'.", nameof(descriptors));
        }

        Descriptors = list;
        ApplyFilter();
    }

    public static IReadOnlyList<ToolDescriptor> CreateBuiltInDescriptors() =>
    [
        new ToolDescriptor(
            Id: LiveMonitorToolViewModel.BuiltInToolId,
            Title: "实时监测",
            Category: "设备工具",
            Description: "实时预览设备画面、调节监测帧率、单帧截图并保存 PNG。",
            Keywords: ["监测", "截图", "实时", "画面", "fps", "monitor", "screenshot", "adb"],
            Capabilities: ToolCapabilities.DeviceRead | ToolCapabilities.DeviceSession | ToolCapabilities.Dialogs,
            Factory: ctx => new LiveMonitorToolViewModel(ctx)),
        new ToolDescriptor(
            Id: DebugCleanupToolViewModel.BuiltInToolId,
            Title: "调试清理",
            Category: "维护工具",
            Description: "使用临时参数执行一次性调试图与日志清理，或保存为全局默认策略。",
            Keywords: ["调试", "清理", "日志", "图片", "debug", "cleanup", "retention"],
            Capabilities: ToolCapabilities.DebugPolicy | ToolCapabilities.Dialogs,
            Factory: ctx => new DebugCleanupToolViewModel(ctx)),
        new ToolDescriptor(
            Id: HeartpickToolViewModel.BuiltInToolId,
            Title: "心动角色榜单",
            Category: "角色工具",
            Description: "离线比较角色偏好、生成拟合分与 80% 名次区间榜单，支持 v2/v1 存档导入导出。",
            Keywords: ["心动", "角色", "榜单", "排序", "偏好", "heartpick", "ranking"],
            Capabilities: ToolCapabilities.CharacterCatalog | ToolCapabilities.ToolStatePersistence | ToolCapabilities.Dialogs,
            Factory: ctx => new HeartpickToolViewModel(ctx)),
    ];

    public bool IsHostTabActive => _isHostTabActive;
    public bool HasFilteredDescriptors => FilteredDescriptors.Count > 0;

    public string SearchText
    {
        get => _searchText;
        set
        {
            var next = value ?? "";
            if (!SetProperty(ref _searchText, next))
                return;
            ApplyFilter();
        }
    }

    public ToolDescriptor? SelectedDescriptor
    {
        get => _selectedDescriptor;
        set
        {
            if (_disposed || ReferenceEquals(_selectedDescriptor, value))
                return;

            var previousTool = _currentTool;
            _selectedDescriptor = value;
            OnPropertyChanged(nameof(SelectedDescriptor));

            previousTool?.OnDeactivated();

            if (value is null)
            {
                CurrentTool = null;
                return;
            }

            if (!_instances.TryGetValue(value.Id, out var nextTool))
            {
                nextTool = value.Factory(_context)
                    ?? throw new InvalidOperationException($"Tool factory for '{value.Id}' returned null.");
                _instances[value.Id] = nextTool;
            }

            CurrentTool = nextTool;
            if (_isHostTabActive)
                nextTool.OnActivated();
        }
    }

    public IToolboxTool? CurrentTool
    {
        get => _currentTool;
        private set => SetProperty(ref _currentTool, value);
    }

    public void SetHostTabActive(bool isActive)
    {
        if (_disposed || _isHostTabActive == isActive)
            return;

        _isHostTabActive = isActive;
        OnPropertyChanged(nameof(IsHostTabActive));

        if (isActive)
        {
            if (SelectedDescriptor is null && FilteredDescriptors.Count > 0)
                SelectedDescriptor = FilteredDescriptors[0];
            else
                CurrentTool?.OnActivated();
        }
        else
        {
            CurrentTool?.OnDeactivated();
        }
    }

    public bool SelectTool(string id)
    {
        if (_disposed || string.IsNullOrWhiteSpace(id))
            return false;

        var descriptor = Descriptors.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.Ordinal));
        if (descriptor is null)
            return false;

        SelectedDescriptor = descriptor;
        return true;
    }

    public T? TryGetTool<T>(string id) where T : class, IToolboxTool
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;
        return _instances.TryGetValue(id, out var tool) ? tool as T : null;
    }

    private void ApplyFilter()
    {
        FilteredDescriptors.Clear();
        for (var i = 0; i < Descriptors.Count; i++)
        {
            var item = Descriptors[i];
            if (item.MatchesQuery(_searchText))
                FilteredDescriptors.Add(item);
        }

        OnPropertyChanged(nameof(HasFilteredDescriptors));
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _isHostTabActive = false;
        _currentTool?.OnDeactivated();

        foreach (var tool in _instances.Values)
            tool.Dispose();

        _instances.Clear();
        _currentTool = null;
    }
}

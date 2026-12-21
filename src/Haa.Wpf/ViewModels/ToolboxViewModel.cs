using System.Collections.ObjectModel;
using Haa.Wpf.Infrastructure;
using Haa.Wpf.Tools;

namespace Haa.Wpf.ViewModels;

public sealed class ToolboxViewModel : ObservableObject, IDisposable
{
    public const string AllCategory = "全部";

    private readonly ToolHostContext _context;
    private readonly Dictionary<string, IToolboxTool> _instances = new(StringComparer.Ordinal);
    private readonly HashSet<string> _openWindows = new(StringComparer.Ordinal);
    private string _selectedCategory = AllCategory;
    private string _searchText = "";
    private ToolDescriptor? _selectedDescriptor;
    private IToolboxTool? _currentTool;
    private bool _isHostTabActive;
    private bool _disposed;

    public IReadOnlyList<ToolDescriptor> Descriptors { get; }
    public IReadOnlyList<string> Categories { get; }
    public ObservableCollection<ToolDescriptor> FilteredDescriptors { get; } = [];
    public RelayCommand<ToolDescriptor> OpenToolCommand { get; }
    public RelayCommand BackToListCommand { get; }

    public event Action<ToolDescriptor, IToolboxTool>? OpenToolWindowRequested;
    public event Action? CloseAllToolWindowsRequested;

    public ToolboxViewModel(ToolHostContext context, IReadOnlyList<ToolDescriptor>? descriptors = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        var list = (descriptors ?? CreateBuiltInDescriptors()).ToList();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var categories = new List<string> { AllCategory };
        foreach (var d in list)
        {
            ArgumentNullException.ThrowIfNull(d);
            if (string.IsNullOrWhiteSpace(d.Id))
                throw new ArgumentException("ToolDescriptor.Id must not be empty.", nameof(descriptors));
            if (!seenIds.Add(d.Id))
                throw new ArgumentException($"Duplicate ToolDescriptor.Id '{d.Id}'.", nameof(descriptors));
            if (!string.IsNullOrWhiteSpace(d.Category) && !categories.Contains(d.Category))
                categories.Add(d.Category);
        }

        Descriptors = list;
        Categories = categories;
        OpenToolCommand = new RelayCommand<ToolDescriptor>(OpenTool);
        BackToListCommand = new RelayCommand(CloseEmbeddedTool);
        ApplyFilter();
    }

    public static IReadOnlyList<ToolDescriptor> CreateBuiltInDescriptors() => BuiltInToolDescriptors.Create();

    public bool IsHostTabActive => _isHostTabActive;
    public bool HasFilteredDescriptors => FilteredDescriptors.Count > 0;
    public bool IsToolOpen => _selectedDescriptor is not null && _currentTool is not null;

    public string SelectedCategory
    {
        get => _selectedCategory;
        set
        {
            if (!SetProperty(ref _selectedCategory, string.IsNullOrWhiteSpace(value) ? AllCategory : value))
                return;
            CloseEmbeddedTool();
            ApplyFilter();
        }
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (!SetProperty(ref _searchText, value ?? "")) return;
            CloseEmbeddedTool();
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

            var next = value is null ? null : GetOrCreateTool(value);
            if (_isHostTabActive) _currentTool?.OnDeactivated();
            _selectedDescriptor = value;
            _currentTool = next;
            OnPropertyChanged(nameof(SelectedDescriptor));
            OnPropertyChanged(nameof(CurrentTool));
            OnPropertyChanged(nameof(IsToolOpen));
            if (_isHostTabActive) next?.OnActivated();
        }
    }

    public IToolboxTool? CurrentTool => _currentTool;

    public void OpenTool(ToolDescriptor? descriptor)
    {
        if (_disposed || descriptor is null) return;

        // Headless callers can still select and inspect any tool without a window host.
        if (!descriptor.OpensInWindow || OpenToolWindowRequested is not { } open)
        {
            SelectedDescriptor = descriptor;
            return;
        }

        if (_selectedDescriptor?.Id == descriptor.Id) CloseEmbeddedTool();
        var tool = GetOrCreateTool(descriptor);
        try
        {
            if (_openWindows.Add(descriptor.Id)) tool.OnActivated();
            open(descriptor, tool);
        }
        catch
        {
            NotifyToolWindowClosed(descriptor.Id);
            throw;
        }
    }

    public void CloseEmbeddedTool() => SelectedDescriptor = null;

    public void NotifyToolWindowClosed(string toolId)
    {
        if (_openWindows.Remove(toolId) && _instances.TryGetValue(toolId, out var tool))
            tool.OnDeactivated();
    }

    public void SetHostTabActive(bool isActive)
    {
        if (_disposed || _isHostTabActive == isActive)
            return;

        _isHostTabActive = isActive;
        OnPropertyChanged(nameof(IsHostTabActive));
        if (isActive) CurrentTool?.OnActivated();
        else CurrentTool?.OnDeactivated();
    }

    public bool SelectTool(string id)
    {
        if (_disposed || string.IsNullOrWhiteSpace(id)) return false;
        var descriptor = Descriptors.FirstOrDefault(d => d.Id == id);
        if (descriptor is null) return false;
        OpenTool(descriptor);
        return true;
    }

    public T? TryGetTool<T>(string id) where T : class, IToolboxTool
        => !string.IsNullOrWhiteSpace(id) && _instances.TryGetValue(id, out var tool) ? tool as T : null;

    private IToolboxTool GetOrCreateTool(ToolDescriptor descriptor)
    {
        if (_instances.TryGetValue(descriptor.Id, out var existing))
            return existing;

        return _instances[descriptor.Id] = descriptor.Factory(_context)
            ?? throw new InvalidOperationException($"Tool factory for '{descriptor.Id}' returned null.");
    }

    private void ApplyFilter()
    {
        FilteredDescriptors.Clear();
        foreach (var item in Descriptors)
            if ((_selectedCategory == AllCategory || item.Category == _selectedCategory) && item.MatchesQuery(_searchText))
                FilteredDescriptors.Add(item);
        OnPropertyChanged(nameof(HasFilteredDescriptors));
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        CloseAllToolWindowsRequested?.Invoke();
        foreach (var id in _openWindows.ToArray())
            NotifyToolWindowClosed(id);
        if (_isHostTabActive) _currentTool?.OnDeactivated();
        _isHostTabActive = false;
        _selectedDescriptor = null;
        foreach (var tool in _instances.Values)
            tool.Dispose();

        _instances.Clear();
        _currentTool = null;
    }
}

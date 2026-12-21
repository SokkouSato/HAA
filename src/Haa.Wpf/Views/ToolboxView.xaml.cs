using System.Windows;
using System.Windows.Controls;
using Haa.Wpf.Tools;
using Haa.Wpf.ViewModels;
using Haa.Wpf.Views.Tools;

namespace Haa.Wpf.Views;

public partial class ToolboxView : UserControl
{
    private readonly Dictionary<string, ToolWindow> _openWindows = new(StringComparer.Ordinal);
    private ToolboxViewModel? _viewModel;
    private Window? _hostWindow;

    public ToolboxView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var window = Window.GetWindow(this);
        if (ReferenceEquals(_hostWindow, window))
            return;

        if (_hostWindow is not null)
            _hostWindow.Closed -= OnHostWindowClosed;

        _hostWindow = window;
        if (_hostWindow is not null)
            _hostWindow.Closed += OnHostWindowClosed;
    }

    private void OnHostWindowClosed(object? sender, EventArgs e)
        => CloseAllOpenToolWindows();

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.OpenToolWindowRequested -= OnOpenToolWindowRequested;
            _viewModel.CloseAllToolWindowsRequested -= CloseAllOpenToolWindows;
            CloseAllOpenToolWindows();
        }

        _viewModel = e.NewValue as ToolboxViewModel;
        if (_viewModel is not null)
        {
            _viewModel.OpenToolWindowRequested += OnOpenToolWindowRequested;
            _viewModel.CloseAllToolWindowsRequested += CloseAllOpenToolWindows;
        }
    }

    private void OnOpenToolWindowRequested(ToolDescriptor descriptor, IToolboxTool tool)
    {
        if (_openWindows.TryGetValue(descriptor.Id, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized)
                existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }

        var host = _viewModel!;
        var template = TryFindResource(new DataTemplateKey(tool.GetType())) as DataTemplate;
        var toolWindow = new ToolWindow(descriptor, tool, template);
        var owner = _hostWindow ?? Window.GetWindow(this) ?? Application.Current?.MainWindow;
        if (owner is not null && owner.IsLoaded && !ReferenceEquals(owner, toolWindow))
            toolWindow.Owner = owner;

        _openWindows[descriptor.Id] = toolWindow;
        toolWindow.Closed += (_, _) =>
        {
            _openWindows.Remove(descriptor.Id);
            host.NotifyToolWindowClosed(descriptor.Id);
        };
        try
        {
            toolWindow.Show();
        }
        catch
        {
            _openWindows.Remove(descriptor.Id);
            throw;
        }
    }

    private void CloseAllOpenToolWindows()
    {
        foreach (var window in _openWindows.Values.ToArray())
            window.Close();
    }
}

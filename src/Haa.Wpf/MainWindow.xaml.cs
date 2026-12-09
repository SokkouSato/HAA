using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Haa.Wpf.Infrastructure;
using Haa.Wpf.ViewModels;
using Haa.Wpf.Views;

namespace Haa.Wpf;

public partial class MainWindow : HandyControl.Controls.Window
{
    private readonly MainViewModel? _vm;
    private readonly DispatcherTimer _toastTimer;
    private TrayIconService? _trayService;
    private bool _hiddenToTray;
    private int _previousTabIndex;

    public MainWindow()
    {
        InitializeComponent();
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastHost.Visibility = Visibility.Collapsed;
        };
        SourceInitialized += OnSourceInitialized;
        StateChanged += OnWindowStateChanged;
        Closed += (_, _) =>
        {
            _trayService?.Dispose();
            _trayService = null;
            WindowsToastHelper.Cleanup();
        };
    }

    public MainWindow(MainViewModel viewModel) : this()
    {
        _vm = viewModel;
        _previousTabIndex = viewModel.SelectedTabIndex;
        DataContext = viewModel;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.BringToFrontRequested += OnBringToFrontRequested;
        viewModel.TrayPreferencesChanged += UpdateTrayIconState;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        if (_vm is null) return;
        _trayService = new TrayIconService(
            this,
            onRestore: OnBringToFrontRequested,
            isRunningProvider: () => _vm.TaskQueue.IsRunning,
            onToggleRun: () => _ = _vm.TaskQueue.LinkStartOrStopAsync(),
            onExit: () => Application.Current?.Shutdown());
        _trayService.Attach();
        UpdateTrayIconState();

        if (WindowState == WindowState.Minimized && _vm.MinimizeToTray)
            HideToTray();
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        if (_vm is null) return;
        if (WindowState == WindowState.Minimized && _vm.MinimizeToTray)
        {
            HideToTray();
        }
        else if (WindowState != WindowState.Minimized && _hiddenToTray)
        {
            _hiddenToTray = false;
            ShowInTaskbar = true;
            UpdateTrayIconState();
        }
    }

    private void HideToTray()
    {
        _hiddenToTray = true;
        UpdateTrayIconState();
        ShowInTaskbar = false;
        Hide();
    }

    public void UpdateTrayIconState()
    {
        if (_vm is null || _trayService is null) return;
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(UpdateTrayIconState);
            return;
        }
        var shouldShow = _vm.ShowTrayIcon || _hiddenToTray;
        _trayService.SetVisible(shouldShow, _vm.TitleText);
    }

    public bool TryShowTrayBalloon(string title, string message, bool isError = false)
        => _trayService?.TryShowBalloon(title, message, isError) == true;

    private void OnBringToFrontRequested()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(OnBringToFrontRequested);
            return;
        }
        _hiddenToTray = false;
        ShowInTaskbar = true;
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
        UpdateTrayIconState();
    }

    public void ShowInAppToast(string title, string message, bool isError = false, double? durationSeconds = null)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => ShowInAppToast(title, message, isError, durationSeconds));
            return;
        }

        var t = (title ?? "").Trim();
        var m = (message ?? "").Trim();
        var text = string.IsNullOrEmpty(m)
            ? (string.IsNullOrEmpty(t) ? "HAA" : t)
            : (string.IsNullOrEmpty(t) || string.Equals(t, "HAA", StringComparison.OrdinalIgnoreCase) || m.StartsWith(t, StringComparison.OrdinalIgnoreCase)
                ? m
                : $"{t} / {m}");

        ToastMessageText.Text = text;
        ToastTimeText.Text = DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss");
        ToastIconFrame.BorderBrush = TryFindResource(isError ? "HaaDangerBrush" : "HaaAccentBrush") as Brush
                                     ?? (isError ? Brushes.Crimson : Brushes.DarkOrange);
        ToastHost.Visibility = Visibility.Visible;
        TransitionHelper.AnimateEntrance(ToastHost, offsetY: 0, offsetX: 16);

        _toastTimer.Stop();
        var effectiveSeconds = durationSeconds ?? (isError ? 4.5 : 3.0);
        if (effectiveSeconds > 0)
        {
            _toastTimer.Interval = TimeSpan.FromSeconds(effectiveSeconds);
            _toastTimer.Start();
        }
    }

    private void OnDismissToastClick(object sender, RoutedEventArgs e)
    {
        _toastTimer.Stop();
        ToastHost.Visibility = Visibility.Collapsed;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.TitleText))
        {
            UpdateTrayIconState();
            return;
        }

        if (e.PropertyName != nameof(MainViewModel.SelectedTabIndex) || _vm is null)
            return;

        var newIndex = _vm.SelectedTabIndex;
        var deltaX = newIndex > _previousTabIndex ? 14 : (newIndex < _previousTabIndex ? -14 : 0);
        _previousTabIndex = newIndex;

        EnsureTabContentLoaded(newIndex);
        if (MainTabControl.Template?.FindName("PART_SelectedContentHost", MainTabControl) is UIElement host)
            TransitionHelper.AnimateEntrance(host, offsetY: 0, offsetX: deltaX);
    }

    public void EnsureTabContentLoaded(int tabIndex)
    {
        if (_vm is null) return;
        switch (tabIndex)
        {
            case 1 when CopilotTab.Content is null:
                CopilotTab.Content = new CopilotView { DataContext = _vm.Copilot };
                break;
            case 2 when ToolboxTab.Content is null:
                ToolboxTab.Content = new ToolboxView { DataContext = _vm.Toolbox };
                break;
            case 3 when SettingsTab.Content is null:
                SettingsTab.Content = new SettingsView { DataContext = _vm.Settings };
                break;
        }
    }
}

using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Haa.Wpf.Infrastructure;
using Haa.Wpf.ViewModels;

namespace Haa.Wpf.Views;

public partial class TaskQueueView : UserControl
{
    private TaskQueueViewModel? _boundVm;
    private ScrollViewer? _logScrollViewer;
    private bool _isPinnedToBottom = true;
    private bool _scrollPending;
    private bool _isProgrammaticScroll;

    public TaskQueueView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachLogScrollViewer();
    }

    private void AttachLogScrollViewer()
    {
        if (_logScrollViewer is not null)
            return;
        _logScrollViewer = FindDescendant<ScrollViewer>(LogListBox);
        if (_logScrollViewer is not null)
            _logScrollViewer.ScrollChanged += OnLogScrollChanged;
    }

    private void SetPinnedToBottom(bool pinned)
    {
        if (_isPinnedToBottom == pinned)
            return;
        _isPinnedToBottom = pinned;
        if (_boundVm is not null)
            _boundVm.IsLogViewPinnedToBottom = pinned;
    }

    private void OnLogPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta > 0)
        {
            // Immediate unpin on upward wheel tick so incoming detailed INFO logs never pull back down
            SetPinnedToBottom(false);
        }
    }

    private void OnLogScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_isProgrammaticScroll || sender is not ScrollViewer sv)
            return;

        // If user explicitly scrolled up, unpin even if new logs arrived in the same frame
        if (e.VerticalChange < -0.5 && Math.Abs(e.ExtentHeightChange) < 0.5)
        {
            SetPinnedToBottom(false);
            return;
        }

        // Only update pin state from pure user viewport movement (ExtentHeight changes from appending logs must never re-pin)
        if (Math.Abs(e.ExtentHeightChange) < 0.5 && Math.Abs(e.VerticalChange) > 0.5)
        {
            var atBottom = sv.ScrollableHeight <= 2.0 || (sv.ScrollableHeight - sv.VerticalOffset) <= 20.0;
            SetPinnedToBottom(atBottom);
        }
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnVmPropertyChanged;
            _boundVm.VisibleLogs.CollectionChanged -= OnLogsCollectionChanged;
        }

        _boundVm = DataContext as TaskQueueViewModel;
        if (_boundVm is not null)
        {
            _boundVm.IsLogViewPinnedToBottom = _isPinnedToBottom;
            _boundVm.PropertyChanged += OnVmPropertyChanged;
            _boundVm.VisibleLogs.CollectionChanged += OnLogsCollectionChanged;
        }
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TaskQueueViewModel.MiddleMode) or nameof(TaskQueueViewModel.SelectedTask))
        {
            TransitionHelper.AnimateEntrance(MiddleScrollHost, offsetY: 6);
        }
    }

    private void OnLogsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            if (_boundVm?.VisibleLogs.Count == 0)
                SetPinnedToBottom(true);
            return;
        }

        // Never touch the ListBox generator from inside its own CollectionChanged notification
        // (forcing layout there raises "ItemsControl is inconsistent with its items source").
        if (e.Action != NotifyCollectionChangedAction.Add || _scrollPending)
            return;

        AttachLogScrollViewer();

        // Respect user reading scroll position: only auto-scroll if already pinned near bottom
        if (!_isPinnedToBottom)
            return;

        _scrollPending = true;
        Dispatcher.BeginInvoke(() =>
        {
            _scrollPending = false;
            if (!_isPinnedToBottom)
                return;
            _isProgrammaticScroll = true;
            try
            {
                if (_logScrollViewer is not null)
                {
                    _logScrollViewer.ScrollToEnd();
                }
                else
                {
                    var count = LogListBox.Items.Count;
                    if (count > 0)
                        LogListBox.ScrollIntoView(LogListBox.Items[count - 1]);
                }
            }
            finally
            {
                _isProgrammaticScroll = false;
            }
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                return match;
            var nested = FindDescendant<T>(child);
            if (nested is not null)
                return nested;
        }
        return null;
    }

    private void OnTaskRowClicked(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is TaskItemViewModel item && DataContext is TaskQueueViewModel vm)
        {
            vm.SelectTask(item);
        }
    }

    private void OnTaskRowRightClicked(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is TaskItemViewModel item && DataContext is TaskQueueViewModel vm)
        {
            if (vm.InvertTaskRightClick && !vm.IsRunning)
            {
                item.IsEnabled = !item.IsEnabled;
                e.Handled = true;
            }
        }
    }

    private void OnPostActionRowClicked(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is TaskQueueViewModel vm)
            vm.SelectPostAction();
    }

    private void OnAddTaskButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.ContextMenu is not null)
        {
            btn.ContextMenu.PlacementTarget = btn;
            btn.ContextMenu.IsOpen = true;
        }
    }
}

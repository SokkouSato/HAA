using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Haa.Wpf.Infrastructure;

namespace Haa.Wpf.Views;

public partial class CopilotView : UserControl
{
    public CopilotView()
    {
        InitializeComponent();
    }

    private void OnSectionExpanded(object sender, RoutedEventArgs e)
    {
        if (sender is not Expander exp || CopilotScrollViewer is null)
            return;

        // Wait one layout pass after expansion, then smoothly scroll the section neatly into view.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (exp.IsExpanded && exp.IsLoaded)
                TransitionHelper.SmoothBringIntoView(CopilotScrollViewer, exp);
        });
    }

    private void OnCodeBoxPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not TextBox tb || CopilotScrollViewer is null)
            return;

        // Prevent mouse-wheel scrolling of the page from getting trapped inside JSON boxes
        // when the box isn't focused or has already reached its top/bottom scroll boundary.
        var atTop = tb.VerticalOffset <= 0.5 && e.Delta > 0;
        var atBottom = tb.VerticalOffset + tb.ViewportHeight >= tb.ExtentHeight - 0.5 && e.Delta < 0;
        if (!tb.IsKeyboardFocused || atTop || atBottom || tb.ExtentHeight <= tb.ViewportHeight + 1)
        {
            e.Handled = true;
            var forwarded = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            {
                RoutedEvent = UIElement.MouseWheelEvent,
                Source = sender
            };
            CopilotScrollViewer.RaiseEvent(forwarded);
        }
    }
}

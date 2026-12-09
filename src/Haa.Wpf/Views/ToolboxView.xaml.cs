using System.Windows;
using System.Windows.Controls;
using Haa.Wpf.ViewModels;

namespace Haa.Wpf.Views;

public partial class ToolboxView : UserControl
{
    public ToolboxView()
    {
        InitializeComponent();
    }

    private void OnMonitorFpsLostFocus(object sender, RoutedEventArgs e)
    {
        if (DataContext is ToolboxViewModel vm) vm.CommitMonitorFpsText();
    }
}

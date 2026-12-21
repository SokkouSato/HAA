using System.Windows;
using System.Windows.Controls;
using Haa.Wpf.ViewModels.Tools;

namespace Haa.Wpf.Views.Tools;

public partial class LiveMonitorToolView : UserControl
{
    public LiveMonitorToolView()
    {
        InitializeComponent();
    }

    private void OnMonitorFpsLostFocus(object sender, RoutedEventArgs e)
    {
        if (DataContext is LiveMonitorToolViewModel vm)
            vm.CommitMonitorFpsText();
    }
}

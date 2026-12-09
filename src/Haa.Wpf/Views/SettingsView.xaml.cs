using System.Windows;
using System.Windows.Controls;
using Haa.Wpf.Infrastructure;
using Haa.Wpf.ViewModels;

namespace Haa.Wpf.Views;

public partial class SettingsView : UserControl
{
    private SettingsViewModel? _boundVm;

    public SettingsView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_boundVm is not null)
            _boundVm.ScrollToSectionRequested -= OnScrollToSectionRequested;

        _boundVm = DataContext as SettingsViewModel;
        if (_boundVm is not null)
            _boundVm.ScrollToSectionRequested += OnScrollToSectionRequested;
    }

    private void OnScrollToSectionRequested(string sectionKey)
    {
        FrameworkElement? target = sectionKey switch
        {
            "Connection" => SectionConnection,
            "Startup" => SectionStartup,
            "Resource" => SectionResource,
            "Schedule" => SectionSchedule,
            "UiAndLog" => SectionUiAndLog,
            "Update" => SectionUpdate,
            "Feedback" => SectionFeedback,
            "About" => SectionAbout,
            "Profiles" => SectionProfiles,
            "Performance" => SectionPerformance,
            _ => null
        };

        if (target is not null && target.Visibility == Visibility.Visible)
        {
            if (target is Expander exp && !exp.IsExpanded)
                exp.IsExpanded = true;
            TransitionHelper.SmoothBringIntoView(SettingsScrollViewer, target);
        }
    }

    private void OnSettingsContentRequestBringIntoView(object sender, RequestBringIntoViewEventArgs e)
    {
        // Prevent WPF focus-recovery (e.g. when clicking "测试连接" / "截图测试" disables the focused button)
        // from hijacking SettingsScrollViewer and yanking the user back to the top.
        e.Handled = true;
    }
}

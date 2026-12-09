using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using Haa.Wpf.Infrastructure;

namespace Haa.Wpf.Views.Controls;

public partial class HelpBadge : UserControl
{
    public static readonly DependencyProperty HelpTextProperty = DependencyProperty.Register(
        nameof(HelpText),
        typeof(string),
        typeof(HelpBadge),
        new PropertyMetadata("", OnHelpTextChanged));

    public static readonly DependencyProperty HasHelpTextProperty = DependencyProperty.Register(
        nameof(HasHelpText),
        typeof(bool),
        typeof(HelpBadge),
        new PropertyMetadata(false));

    public string HelpText
    {
        get => (string)GetValue(HelpTextProperty);
        set => SetValue(HelpTextProperty, value);
    }

    public bool HasHelpText
    {
        get => (bool)GetValue(HasHelpTextProperty);
        private set => SetValue(HasHelpTextProperty, value);
    }

    public HelpBadge()
    {
        InitializeComponent();
    }

    private static void OnHelpTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var ctrl = (HelpBadge)d;
        var text = (e.NewValue as string)?.Trim() ?? "";
        ctrl.HasHelpText = text.Length > 0;
        ctrl.Visibility = ctrl.HasHelpText ? Visibility.Visible : Visibility.Collapsed;
        // Built in code so the text never depends on binding resolution inside a detached ToolTip.
        ctrl.ToolTip = ctrl.HasHelpText
            ? new ToolTip
            {
                Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 300 }
            }
            : null;
    }

    private void OnMouseEnter(object sender, MouseEventArgs e)
    {
        var dur = TransitionHelper.Duration <= TimeSpan.Zero
            ? TimeSpan.Zero
            : TimeSpan.FromMilliseconds(140);
        BadgeBorder.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, new Duration(dur)));
    }

    private void OnMouseLeave(object sender, MouseEventArgs e)
    {
        var dur = TransitionHelper.Duration <= TimeSpan.Zero
            ? TimeSpan.Zero
            : TimeSpan.FromMilliseconds(140);
        BadgeBorder.BeginAnimation(OpacityProperty, new DoubleAnimation(0.78, new Duration(dur)));
    }
}

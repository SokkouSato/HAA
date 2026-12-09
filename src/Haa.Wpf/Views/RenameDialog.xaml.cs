using System.Windows;

namespace Haa.Wpf.Views;

public partial class RenameDialog : Window
{
    public string ResultText { get; private set; } = "";

    public RenameDialog(string title, string label, string initialValue)
    {
        InitializeComponent();
        Title = title;
        PromptLabel.Text = label;
        InputBox.Text = initialValue ?? "";
        Loaded += (_, _) =>
        {
            InputBox.Focus();
            InputBox.SelectAll();
        };
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        ResultText = InputBox.Text?.Trim() ?? "";
        DialogResult = true;
    }
}

using System.Windows;
using Haa.Wpf.Tools;

namespace Haa.Wpf.Views.Tools;

public partial class ToolWindow : HandyControl.Controls.Window
{
    public string ToolId { get; }

    public ToolWindow(ToolDescriptor descriptor, IToolboxTool tool, DataTemplate? template = null)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(tool);

        InitializeComponent();
        ToolId = descriptor.Id;
        Title = descriptor.Title;
        ToolHost.ContentTemplate = template;
        ToolHost.Content = tool;
    }
}

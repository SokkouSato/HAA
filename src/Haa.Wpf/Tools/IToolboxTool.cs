namespace Haa.Wpf.Tools;

/// <summary>
/// Lifecycle contract implemented by every isolated toolbox tool ViewModel hosted inside the Toolbox shell.
/// </summary>
public interface IToolboxTool : IDisposable
{
    string ToolId { get; }
    void OnActivated();
    void OnDeactivated();
}

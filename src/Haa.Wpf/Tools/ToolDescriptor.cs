namespace Haa.Wpf.Tools;

[Flags]
public enum ToolCapabilities
{
    None = 0,
    DeviceRead = 1 << 0,
    DeviceSession = 1 << 1,
    DebugPolicy = 1 << 2,
    CharacterCatalog = 1 << 3,
    ToolStatePersistence = 1 << 4,
    Dialogs = 1 << 5,
}

/// <summary>
/// Declarative descriptor registering a toolbox tool with metadata and a lazy instantiation factory.
/// </summary>
public sealed record ToolDescriptor(
    string Id,
    string Title,
    string Category,
    string Description,
    IReadOnlyList<string> Keywords,
    ToolCapabilities Capabilities,
    Func<ToolHostContext, IToolboxTool> Factory,
    bool OpensInWindow = false)
{
    public bool MatchesQuery(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return true;

        var q = query.Trim();
        if (Id.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            Category.Contains(q, StringComparison.OrdinalIgnoreCase) ||
            Description.Contains(q, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        for (var i = 0; i < Keywords.Count; i++)
        {
            if (Keywords[i].Contains(q, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }
}

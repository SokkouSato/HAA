using Haa.Core.Config;
using Haa.Core.Formation;
using Haa.Core.Maa;
using Haa.Core.Runner;
using Haa.Wpf.Infrastructure;

namespace Haa.Wpf.Tools;

/// <summary>
/// Narrow capability context injected into toolbox tool factories.
/// Exposes strictly scoped, read-only or policy-gated interfaces without leaking core mutable state.
/// </summary>
public sealed class ToolHostContext
{
    public IDeviceConnectionReadModel Connection { get; }
    public IMaaConnectOptionsBuilder ConnectOptionsBuilder { get; }
    public Func<IMaaSession> SessionFactory { get; }
    public IDebugRetentionPolicyService RetentionPolicy { get; }
    public ICharacterCatalogService CharacterCatalog { get; }
    public IToolStateStore ToolStateStore { get; }
    public IDialogService Dialogs { get; }
    public IUiDispatcher Dispatcher { get; }
    public string AppRoot { get; }

    public ToolHostContext(
        IDeviceConnectionReadModel connection,
        IMaaConnectOptionsBuilder connectOptionsBuilder,
        Func<IMaaSession> sessionFactory,
        IDebugRetentionPolicyService retentionPolicy,
        ICharacterCatalogService characterCatalog,
        IToolStateStore toolStateStore,
        IDialogService dialogs,
        IUiDispatcher dispatcher,
        string appRoot)
    {
        Connection = connection ?? throw new ArgumentNullException(nameof(connection));
        ConnectOptionsBuilder = connectOptionsBuilder ?? throw new ArgumentNullException(nameof(connectOptionsBuilder));
        SessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));
        RetentionPolicy = retentionPolicy ?? throw new ArgumentNullException(nameof(retentionPolicy));
        CharacterCatalog = characterCatalog ?? throw new ArgumentNullException(nameof(characterCatalog));
        ToolStateStore = toolStateStore ?? throw new ArgumentNullException(nameof(toolStateStore));
        Dialogs = dialogs ?? throw new ArgumentNullException(nameof(dialogs));
        Dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        ArgumentException.ThrowIfNullOrWhiteSpace(appRoot);
        AppRoot = Path.GetFullPath(appRoot);
    }
}

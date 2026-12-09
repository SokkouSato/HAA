using System.Windows;
using System.Windows.Threading;

namespace Haa.Wpf.Infrastructure;

public interface IUiDispatcher
{
    bool CheckAccess();
    void Invoke(Action action);
    void BeginInvoke(Action action, DispatcherPriority priority = DispatcherPriority.Normal);
}

public sealed class WpfDispatcher : IUiDispatcher
{
    private readonly Dispatcher _dispatcher;

    public WpfDispatcher(Dispatcher? dispatcher = null)
    {
        _dispatcher = dispatcher ?? Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
    }

    public bool CheckAccess() => _dispatcher.CheckAccess();

    public void Invoke(Action action)
    {
        if (_dispatcher.CheckAccess())
            action();
        else
            _dispatcher.Invoke(action);
    }

    public void BeginInvoke(Action action, DispatcherPriority priority = DispatcherPriority.Normal)
    {
        _dispatcher.BeginInvoke(action, priority);
    }
}

public sealed class ImmediateDispatcher : IUiDispatcher
{
    public bool CheckAccess() => true;
    public void Invoke(Action action) => action();
    public void BeginInvoke(Action action, DispatcherPriority priority = DispatcherPriority.Normal) => action();
}

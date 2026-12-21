using Haa.Core.Runner;
using Haa.Wpf.Infrastructure;
using Haa.Wpf.Tools;

namespace Haa.Wpf.ViewModels.Tools;

/// <summary>
/// Built-in Toolbox Tool ("debug_cleanup"):
/// Runs one-off debug/log cleanup with temporary overrides without mutating global haa.json defaults,
/// and provides an explicit action to promote current parameters to the global default retention policy.
/// </summary>
public sealed class DebugCleanupToolViewModel : ObservableObject, IToolboxTool
{
    public const string BuiltInToolId = "debug_cleanup";

    private readonly IDebugRetentionPolicyService _retentionPolicy;
    private readonly IUiDispatcher _dispatcher;
    private readonly IDialogService _dialogs;

    private int _defaultLogRetentionDays;
    private int _defaultMaxDebugImages;
    private int _overrideRetentionDays;
    private int _overrideMaxImages;
    private bool _isCleaning;
    private string _cleanupStatus = "";
    private string _directoryStatsSummary = "点击刷新查看 debug / logs 目录占用。";
    private CancellationTokenSource? _statsCts;
    private int _disposed;

    public string ToolId => BuiltInToolId;

    public DebugCleanupToolViewModel(ToolHostContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _retentionPolicy = context.RetentionPolicy;
        _dispatcher = context.Dispatcher;
        _dialogs = context.Dialogs;

        var initial = _retentionPolicy.GetCurrentPolicy();
        _defaultLogRetentionDays = initial.LogRetentionDays;
        _defaultMaxDebugImages = initial.MaxDebugImages;
        _overrideRetentionDays = initial.LogRetentionDays;
        _overrideMaxImages = initial.MaxDebugImages;

        _retentionPolicy.PolicyChanged += OnPolicyChanged;

        CleanDebugNowCommand = new AsyncRelayCommand(CleanDebugNowAsync, () => !IsCleaning);
        SaveAsDefaultPolicyCommand = new RelayCommand(SaveAsDefaultPolicy, () => HasUnsavedPolicyChanges);
        ResetToDefaultsCommand = new RelayCommand(ResetToDefaults, () => HasUnsavedPolicyChanges);
        RefreshStatsCommand = new AsyncRelayCommand(RefreshStatsAsync);
    }

    public AsyncRelayCommand CleanDebugNowCommand { get; }
    public RelayCommand SaveAsDefaultPolicyCommand { get; }
    public RelayCommand ResetToDefaultsCommand { get; }
    public AsyncRelayCommand RefreshStatsCommand { get; }

    public int DefaultLogRetentionDays => _defaultLogRetentionDays;
    public int DefaultMaxDebugImages => _defaultMaxDebugImages;

    public string DefaultPolicySummary =>
        $"当前全局默认策略：保留 {_defaultLogRetentionDays} 天 / 最多 {_defaultMaxDebugImages} 张调试图";

    public int OverrideRetentionDays
    {
        get => _overrideRetentionDays;
        set
        {
            var clamped = DebugRetentionPolicyService.ClampLogRetentionDays(value);
            if (!SetProperty(ref _overrideRetentionDays, clamped))
                return;
            NotifyPolicyDirtyState();
        }
    }

    public int OverrideMaxImages
    {
        get => _overrideMaxImages;
        set
        {
            var clamped = DebugRetentionPolicyService.ClampMaxDebugImages(value);
            if (!SetProperty(ref _overrideMaxImages, clamped))
                return;
            NotifyPolicyDirtyState();
        }
    }

    public bool HasUnsavedPolicyChanges =>
        _overrideRetentionDays != _defaultLogRetentionDays ||
        _overrideMaxImages != _defaultMaxDebugImages;

    public bool IsCleaning
    {
        get => _isCleaning;
        private set
        {
            if (SetProperty(ref _isCleaning, value))
                CleanDebugNowCommand.RaiseCanExecuteChanged();
        }
    }

    public string CleanupStatus
    {
        get => _cleanupStatus;
        private set => SetProperty(ref _cleanupStatus, value);
    }

    public string DirectoryStatsSummary
    {
        get => _directoryStatsSummary;
        private set => SetProperty(ref _directoryStatsSummary, value);
    }

    public void OnActivated()
    {
        var current = _retentionPolicy.GetCurrentPolicy();
        if (current.LogRetentionDays != _defaultLogRetentionDays ||
            current.MaxDebugImages != _defaultMaxDebugImages)
        {
            ApplyPolicySnapshotOnUi(current);
        }

        _ = RefreshStatsSafeAsync();
    }

    public void OnDeactivated()
    {
        CancelStatsScan();
    }

    public async Task CleanDebugNowAsync()
    {
        if (Volatile.Read(ref _disposed) != 0 || IsCleaning)
            return;

        IsCleaning = true;
        try
        {
            var days = OverrideRetentionDays;
            var maxImages = OverrideMaxImages;
            var result = await _retentionPolicy.CleanAsync(
                overrideRetentionDays: days,
                overrideMaxImages: maxImages).ConfigureAwait(false);

            _dispatcher.Invoke(() =>
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return;

                var kb = result.FreedBytes / 1024.0;
                CleanupStatus = result.DeletedFiles > 0
                    ? $"已清理 {result.DeletedFiles} 个调试文件，释放 {kb:F1} KB（本次参数：{result.EffectiveRetentionDays} 天 / {result.EffectiveMaxImages} 张）。"
                    : $"debug / logs 目录无需清理（本次参数：{result.EffectiveRetentionDays} 天 / {result.EffectiveMaxImages} 张）。";
            });

            await RefreshStatsSafeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() => CleanupStatus = $"清理失败：{ex.Message}");
        }
        finally
        {
            _dispatcher.Invoke(() => IsCleaning = false);
        }
    }

    public void SaveAsDefaultPolicy()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var updated = _retentionPolicy.UpdateDefaults(OverrideRetentionDays, OverrideMaxImages);
        ApplyPolicySnapshotOnUi(updated);
        CleanupStatus = $"已保存为全局默认策略：保留 {updated.LogRetentionDays} 天 / 最多 {updated.MaxDebugImages} 张。";
        _dialogs.ShowToast("HAA", "默认清理策略已更新并同步至设置", systemNotify: false);
    }

    public void ResetToDefaults()
    {
        OverrideRetentionDays = _defaultLogRetentionDays;
        OverrideMaxImages = _defaultMaxDebugImages;
    }

    public async Task RefreshStatsAsync()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        CancelStatsScan();
        var cts = new CancellationTokenSource();
        _statsCts = cts;

        try
        {
            var stats = await _retentionPolicy.GetStatsAsync(cts.Token).ConfigureAwait(false);
            if (cts.IsCancellationRequested || Volatile.Read(ref _disposed) != 0)
                return;

            var summary = $"当前占用：{stats.TotalFiles} 个文件（图片 {stats.ImageCount} / 日志 {stats.LogCount}，共 {FormatBytes(stats.TotalBytes)}）";
            if (_dispatcher.CheckAccess())
                DirectoryStatsSummary = summary;
            else
                _dispatcher.BeginInvoke(() => DirectoryStatsSummary = summary);
        }
        catch (OperationCanceledException)
        {
            // Ignored when tool deactivates or a newer refresh supersedes it.
        }
    }

    private async Task RefreshStatsSafeAsync()
    {
        try
        {
            await RefreshStatsAsync().ConfigureAwait(false);
        }
        catch
        {
            // Non-critical diagnostic display.
        }
    }

    private void OnPolicyChanged(DebugRetentionPolicySnapshot snapshot)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (_dispatcher.CheckAccess())
            ApplyPolicySnapshotOnUi(snapshot);
        else
            _dispatcher.BeginInvoke(() => ApplyPolicySnapshotOnUi(snapshot));
    }

    private void ApplyPolicySnapshotOnUi(DebugRetentionPolicySnapshot snapshot)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        _defaultLogRetentionDays = snapshot.LogRetentionDays;
        _defaultMaxDebugImages = snapshot.MaxDebugImages;
        _overrideRetentionDays = snapshot.LogRetentionDays;
        _overrideMaxImages = snapshot.MaxDebugImages;

        OnPropertyChanged(nameof(DefaultLogRetentionDays));
        OnPropertyChanged(nameof(DefaultMaxDebugImages));
        OnPropertyChanged(nameof(DefaultPolicySummary));
        OnPropertyChanged(nameof(OverrideRetentionDays));
        OnPropertyChanged(nameof(OverrideMaxImages));
        NotifyPolicyDirtyState();
    }

    private void NotifyPolicyDirtyState()
    {
        OnPropertyChanged(nameof(HasUnsavedPolicyChanges));
        SaveAsDefaultPolicyCommand.RaiseCanExecuteChanged();
        ResetToDefaultsCommand.RaiseCanExecuteChanged();
    }

    private void CancelStatsScan()
    {
        var cts = Interlocked.Exchange(ref _statsCts, null);
        if (cts is null)
            return;

        try { cts.Cancel(); } catch { }
        try { cts.Dispose(); } catch { }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        return $"{bytes / (1024.0 * 1024.0):F2} MB";
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _retentionPolicy.PolicyChanged -= OnPolicyChanged;
        CancelStatsScan();
    }
}

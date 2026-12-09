using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Haa.Core.Config;
using Haa.Core.Emulator;
using Haa.Core.Maa;
using Haa.Core.Runner;
using Haa.Wpf.Infrastructure;

namespace Haa.Wpf.ViewModels;

/// <summary>
/// Tab 3 ("小工具"):
/// Pill 0: Live Device Monitor (1–30 FPS persistent controller loop + single-shot snapshot + PNG save)
/// Pill 1: Debug Image & Log Cleanup
/// Reuses the exact same global ConnectionViewModel instance.
/// </summary>
public sealed class ToolboxViewModel : ObservableObject, IDisposable
{
    public const int MinMonitorFps = 1;
    public const int MaxMonitorFps = 30;

    private readonly string _appRoot;
    private readonly ConfigStore _configStore;
    private readonly EmulatorDiscovery _discovery;
    private readonly IMaaRuntimeFactory _runtimeFactory;
    private readonly IUiDispatcher _dispatcher;
    private readonly IDialogService _dialogs;

    private int _selectedToolIndex;
    private bool _isCapturing;
    private bool _isMonitoring;
    private int _monitorFps = 10;
    private string _monitorFpsText = "10";
    private WriteableBitmap? _capturedImage;
    private string _captureStatus = "";
    private string _cleanupStatus = "";
    private CancellationTokenSource? _monitorCts;
    private Task? _monitorTask;

    public ConnectionViewModel Connection { get; }

    public ToolboxViewModel(
        string appRoot,
        ConfigStore configStore,
        ConnectionViewModel connection,
        EmulatorDiscovery discovery,
        IMaaRuntimeFactory runtimeFactory,
        IUiDispatcher dispatcher,
        IDialogService dialogs)
    {
        _appRoot = Path.GetFullPath(appRoot);
        _configStore = configStore;
        Connection = connection;
        _discovery = discovery;
        _runtimeFactory = runtimeFactory;
        _dispatcher = dispatcher;
        _dialogs = dialogs;

        ToggleMonitoringCommand = new RelayCommand(ToggleMonitoring);
        CaptureScreenshotCommand = new AsyncRelayCommand(CaptureScreenshotAsync, () => !IsCapturing && !IsMonitoring);
        SaveScreenshotCommand = new RelayCommand(SaveScreenshot, () => CapturedImage is not null);
        CleanDebugNowCommand = new AsyncRelayCommand(CleanDebugNowAsync);
    }

    public RelayCommand ToggleMonitoringCommand { get; }
    public AsyncRelayCommand CaptureScreenshotCommand { get; }
    public RelayCommand SaveScreenshotCommand { get; }
    public AsyncRelayCommand CleanDebugNowCommand { get; }

    public int SelectedToolIndex
    {
        get => _selectedToolIndex;
        set
        {
            if (SetProperty(ref _selectedToolIndex, value))
            {
                OnPropertyChanged(nameof(IsCaptureToolSelected));
                OnPropertyChanged(nameof(IsCleanupToolSelected));
                if (!IsCaptureToolSelected && IsMonitoring)
                    StopMonitoring();
            }
        }
    }

    public bool IsCaptureToolSelected => SelectedToolIndex == 0;
    public bool IsCleanupToolSelected => SelectedToolIndex == 1;

    public bool IsCapturing
    {
        get => _isCapturing;
        private set
        {
            if (SetProperty(ref _isCapturing, value))
                CaptureScreenshotCommand.RaiseCanExecuteChanged();
        }
    }

    public bool IsMonitoring
    {
        get => _isMonitoring;
        private set
        {
            if (SetProperty(ref _isMonitoring, value))
            {
                OnPropertyChanged(nameof(MonitorButtonText));
                CaptureScreenshotCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string MonitorButtonText => IsMonitoring ? "停止" : "开始监测";

    public int MonitorFps
    {
        get => _monitorFps;
        set
        {
            var clamped = Math.Clamp(value, MinMonitorFps, MaxMonitorFps);
            if (_monitorFps != clamped)
            {
                _monitorFps = clamped;
                OnPropertyChanged(nameof(MonitorFps));
            }
            var normalizedText = clamped.ToString();
            if (_monitorFpsText != normalizedText)
            {
                _monitorFpsText = normalizedText;
                OnPropertyChanged(nameof(MonitorFpsText));
            }
        }
    }

    public string MonitorFpsText
    {
        get => _monitorFpsText;
        set
        {
            var text = value ?? "";
            if (!SetProperty(ref _monitorFpsText, text))
                return;

            if (int.TryParse(text.Trim(), out var parsed))
            {
                var clamped = Math.Clamp(parsed, MinMonitorFps, MaxMonitorFps);
                if (_monitorFps != clamped)
                {
                    _monitorFps = clamped;
                    OnPropertyChanged(nameof(MonitorFps));
                }
            }
        }
    }

    public void CommitMonitorFpsText() => MonitorFps = int.TryParse(_monitorFpsText.Trim(), out var v) ? v : _monitorFps;

    public WriteableBitmap? CapturedImage
    {
        get => _capturedImage;
        private set
        {
            if (SetProperty(ref _capturedImage, value))
                SaveScreenshotCommand.RaiseCanExecuteChanged();
        }
    }

    public string CaptureStatus
    {
        get => _captureStatus;
        private set => SetProperty(ref _captureStatus, value);
    }

    public string CleanupStatus
    {
        get => _cleanupStatus;
        private set => SetProperty(ref _cleanupStatus, value);
    }

    public int LogRetentionDays
    {
        get => _configStore.Current.Ui.LogRetentionDays;
        set
        {
            var clamped = Math.Clamp(value, 1, 30);
            if (_configStore.Current.Ui.LogRetentionDays == clamped) return;
            _configStore.Current.Ui.LogRetentionDays = clamped;
            OnPropertyChanged(nameof(LogRetentionDays));
            _configStore.ScheduleSave();
        }
    }

    public int MaxDebugImages
    {
        get => _configStore.Current.Ui.MaxDebugImages;
        set
        {
            var clamped = Math.Clamp(value, 10, 2000);
            if (_configStore.Current.Ui.MaxDebugImages == clamped) return;
            _configStore.Current.Ui.MaxDebugImages = clamped;
            OnPropertyChanged(nameof(MaxDebugImages));
            _configStore.ScheduleSave();
        }
    }

    public void ToggleMonitoring()
    {
        CommitMonitorFpsText();
        if (IsMonitoring)
            StopMonitoring();
        else
            StartMonitoring();
    }

    public Task StartMonitoringAsync()
    {
        StartMonitoring();
        return _monitorTask ?? Task.CompletedTask;
    }

    public void StartMonitoring()
    {
        if (IsMonitoring || IsCapturing)
            return;

        if (string.IsNullOrWhiteSpace(Connection.AdbPath) || string.IsNullOrWhiteSpace(Connection.Address))
        {
            CaptureStatus = "请先配置 ADB 路径与设备地址。";
            return;
        }

        CommitMonitorFpsText();
        var cts = new CancellationTokenSource();
        _monitorCts = cts;
        IsMonitoring = true;
        CaptureStatus = "连接中...";
        _monitorTask = Task.Run(() => RunMonitorLoopAsync(cts.Token));
    }

    public void StopMonitoring()
    {
        var cts = _monitorCts;
        _monitorCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
        IsMonitoring = false;
    }

    private async Task RunMonitorLoopAsync(CancellationToken ct)
    {
        var adb = Connection.AdbPath.Trim();
        var addr = Connection.Address.Trim();
        var timeout = TimeSpan.FromSeconds(Math.Clamp(Connection.ConnectTimeoutSeconds, 3, 30));

        try
        {
            var opts = await BuildConnectOptionsAsync(adb, addr, timeout, ct).ConfigureAwait(false);
            using var session = _runtimeFactory.CreateSession();
            var ok = await session.ConnectControllerAsync(opts, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
                return;

            if (!ok)
            {
                _dispatcher.Invoke(() => CaptureStatus = "监测启动失败：无法连接设备。");
                return;
            }

            var fpsWindowSw = Stopwatch.StartNew();
            long fpsWindowFrames = 0;
            double measuredFps = 0;

            while (!ct.IsCancellationRequested)
            {
                var tickSw = Stopwatch.StartNew();
                var targetFps = Math.Clamp(MonitorFps, MinMonitorFps, MaxMonitorFps);
                var frame = await session.CaptureScreenAsync(ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                    break;

                if (frame is not null)
                {
                    fpsWindowFrames++;
                    var windowSec = fpsWindowSw.Elapsed.TotalSeconds;
                    if (windowSec >= 0.8)
                    {
                        measuredFps = fpsWindowFrames / windowSec;
                        fpsWindowFrames = 0;
                        fpsWindowSw.Restart();
                    }

                    var actualFps = measuredFps > 0 ? measuredFps : targetFps;
                    _dispatcher.Invoke(() =>
                    {
                        if (ct.IsCancellationRequested) return;
                        UpdateCapturedBitmap(frame);
                        CaptureStatus = $"{frame.Width}×{frame.Height} / {actualFps:F1} FPS";
                    });
                }
                else
                {
                    _dispatcher.Invoke(() => CaptureStatus = "监测中等待画面帧...");
                }

                var intervalMs = 1000.0 / targetFps;
                var delayMs = (int)Math.Round(intervalMs - tickSw.Elapsed.TotalMilliseconds);
                if (delayMs > 1)
                {
                    try { await Task.Delay(delayMs, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected when user stops monitoring.
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() => CaptureStatus = $"监测异常：{ex.Message}");
        }
        finally
        {
            _dispatcher.Invoke(() =>
            {
                IsMonitoring = false;
                if (!CaptureStatus.StartsWith("监测异常", StringComparison.Ordinal) &&
                    !CaptureStatus.StartsWith("监测启动失败", StringComparison.Ordinal))
                {
                    CaptureStatus = CapturedImage is not null
                        ? $"{CapturedImage.PixelWidth}×{CapturedImage.PixelHeight}"
                        : "";
                }
            });
        }
    }

    public async Task CaptureScreenshotAsync()
    {
        if (IsMonitoring || IsCapturing)
            return;

        if (string.IsNullOrWhiteSpace(Connection.AdbPath) || string.IsNullOrWhiteSpace(Connection.Address))
        {
            CaptureStatus = "请先配置 ADB 路径与设备地址。";
            return;
        }

        IsCapturing = true;
        CaptureStatus = "连接中...";

        try
        {
            var sw = Stopwatch.StartNew();
            var adb = Connection.AdbPath.Trim();
            var addr = Connection.Address.Trim();
            var timeout = TimeSpan.FromSeconds(Math.Clamp(Connection.ConnectTimeoutSeconds, 3, 30));

            var frame = await Task.Run(async () =>
            {
                var opts = await BuildConnectOptionsAsync(adb, addr, timeout, CancellationToken.None).ConfigureAwait(false);
                using var session = _runtimeFactory.CreateSession();
                var ok = await session.ConnectControllerAsync(opts).ConfigureAwait(false);
                if (!ok) return null;
                return await session.CaptureScreenAsync().ConfigureAwait(false);
            });

            _dispatcher.Invoke(() =>
            {
                if (frame is null)
                {
                    CaptureStatus = "截屏失败：无法连接设备或获取图像帧。";
                    return;
                }

                UpdateCapturedBitmap(frame);
                CaptureStatus = $"{frame.Width}×{frame.Height} / {sw.ElapsedMilliseconds} ms";
            });
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() => CaptureStatus = $"截屏异常：{ex.Message}");
        }
        finally
        {
            _dispatcher.Invoke(() => IsCapturing = false);
        }
    }

    private async Task<MaaConnectOptions> BuildConnectOptionsAsync(
        string adbPath,
        string address,
        TimeSpan timeout,
        CancellationToken ct)
    {
        if (EmulatorDiscovery.IsTcpAddress(address))
            await _discovery.EnsureTcpConnectedAsync(adbPath, address, ct).ConfigureAwait(false);

        var screencap = Connection.LdExtrasEnabled
            ? MaaAdbScreencapMethods.Default | MaaAdbScreencapMethods.EmulatorExtras
            : MaaAdbScreencapMethods.Default;
        var extraConfig = "{}";

        if (Connection.LdExtrasEnabled)
        {
            var (ldDir, ldPid) = await _discovery.ResolveLdPlayerPidAsync(
                adbPath, Connection.EmulatorPath, Connection.LdIndex, ct).ConfigureAwait(false);
            if (ldPid is > 0 && !string.IsNullOrWhiteSpace(ldDir))
                extraConfig = NativeMaaSession.BuildAdbExtraConfigJson(true, ldDir, ldPid);
        }

        return new MaaConnectOptions(
            AdbPath: adbPath,
            Address: address,
            ScreencapMethods: screencap,
            ConfigJson: extraConfig,
            Timeout: timeout);
    }

    private void UpdateCapturedBitmap(MaaImageFrame frame)
    {
        var format = frame.Channels == 4 ? PixelFormats.Bgra32 : PixelFormats.Bgr24;
        var existing = _capturedImage;
        if (existing is not null &&
            existing.PixelWidth == frame.Width &&
            existing.PixelHeight == frame.Height &&
            existing.Format == format)
        {
            existing.WritePixels(new Int32Rect(0, 0, frame.Width, frame.Height), frame.RawBgrData, frame.Width * frame.Channels, 0);
            return;
        }

        CapturedImage = CreateWriteableBitmap(frame);
    }

    public static WriteableBitmap CreateWriteableBitmap(MaaImageFrame frame)
    {
        var format = frame.Channels == 4 ? PixelFormats.Bgra32 : PixelFormats.Bgr24;
        var stride = frame.Width * frame.Channels;
        var bmp = new WriteableBitmap(frame.Width, frame.Height, 96, 96, format, null);
        bmp.WritePixels(new Int32Rect(0, 0, frame.Width, frame.Height), frame.RawBgrData, stride, 0);
        return bmp;
    }

    private void SaveScreenshot()
    {
        if (CapturedImage is null) return;
        var fileName = $"haa_capture_{DateTime.Now:yyyyMMdd_HHmmss}.png";
        var path = _dialogs.SaveFile("保存截图", "PNG 图像 (*.png)|*.png", fileName);
        if (string.IsNullOrWhiteSpace(path)) return;

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(CapturedImage));
        using var fs = File.Create(path);
        encoder.Save(fs);
        CaptureStatus = $"已保存 PNG：{path}";
        _dialogs.ShowToast("HAA", $"截图已保存：{Path.GetFileName(path)}", systemNotify: false);
    }

    public async Task CleanDebugNowAsync()
    {
        var debugDir = Path.Combine(_appRoot, "debug");
        var days = LogRetentionDays;
        var cap = MaxDebugImages;

        var report = await Task.Run(() => DebugCleanupService.Clean(debugDir, days, cap));
        _dispatcher.Invoke(() =>
        {
            var kb = report.FreedBytes / 1024.0;
            CleanupStatus = report.DeletedFiles > 0
                ? $"已清理 {report.DeletedFiles} 个调试文件，释放 {kb:F1} KB。"
                : "debug 目录无需清理。";
        });
    }

    public void Dispose() => StopMonitoring();
}

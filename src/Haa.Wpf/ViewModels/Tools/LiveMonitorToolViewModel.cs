using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Haa.Core.Maa;
using Haa.Wpf.Infrastructure;
using Haa.Wpf.Tools;

namespace Haa.Wpf.ViewModels.Tools;

/// <summary>
/// Built-in Toolbox Tool ("live_monitor"):
/// 1–30 FPS live device screen monitor, single-shot screenshot capture, and PNG export.
/// Uses <see cref="IMaaConnectOptionsBuilder"/> and generation-guarded cancellation to prevent stop/start races.
/// </summary>
public sealed class LiveMonitorToolViewModel : ObservableObject, IToolboxTool
{
    public const string BuiltInToolId = "live_monitor";
    public const int MinMonitorFps = 1;
    public const int MaxMonitorFps = 30;

    private readonly IDeviceConnectionReadModel _connection;
    private readonly IMaaConnectOptionsBuilder _connectOptionsBuilder;
    private readonly Func<IMaaSession> _sessionFactory;
    private readonly IUiDispatcher _dispatcher;
    private readonly IDialogService _dialogs;
    private readonly object _monitorGate = new();

    private bool _isCapturing;
    private bool _isMonitoring;
    private int _monitorFps = 10;
    private string _monitorFpsText = "10";
    private WriteableBitmap? _capturedImage;
    private string _captureStatus = "";
    private string _lockedAdbPath = "";
    private string _lockedAddress = "";
    private string _lockedTargetSummary = "";
    private string _targetChangedNotice = "";
    private long _monitorGeneration;
    private CancellationTokenSource? _monitorCts;
    private Task? _monitorTask;
    private int _disposed;

    public string ToolId => BuiltInToolId;

    public LiveMonitorToolViewModel(ToolHostContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        _connection = context.Connection;
        _connectOptionsBuilder = context.ConnectOptionsBuilder;
        _sessionFactory = context.SessionFactory;
        _dispatcher = context.Dispatcher;
        _dialogs = context.Dialogs;

        _connection.ConnectionChanged += OnConnectionChanged;

        ToggleMonitoringCommand = new RelayCommand(ToggleMonitoring);
        CaptureScreenshotCommand = new AsyncRelayCommand(CaptureScreenshotAsync, () => !IsCapturing && !IsMonitoring);
        SaveScreenshotCommand = new RelayCommand(SaveScreenshot, () => CapturedImage is not null);
    }

    public RelayCommand ToggleMonitoringCommand { get; }
    public AsyncRelayCommand CaptureScreenshotCommand { get; }
    public RelayCommand SaveScreenshotCommand { get; }

    public string CurrentTargetSummary
    {
        get
        {
            var addr = (_connection.Address ?? "").Trim();
            if (string.IsNullOrWhiteSpace(addr))
                return "未配置设备";

            var preset = (_connection.PresetName ?? "").Trim();
            return string.IsNullOrWhiteSpace(preset) ? addr : $"{preset} - {addr}";
        }
    }

    public string LockedTargetSummary
    {
        get => _lockedTargetSummary;
        private set => SetProperty(ref _lockedTargetSummary, value);
    }

    public string TargetChangedNotice
    {
        get => _targetChangedNotice;
        private set
        {
            if (SetProperty(ref _targetChangedNotice, value))
                OnPropertyChanged(nameof(HasTargetChangedNotice));
        }
    }

    public bool HasTargetChangedNotice => !string.IsNullOrWhiteSpace(_targetChangedNotice);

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

    public void CommitMonitorFpsText() =>
        MonitorFps = int.TryParse(_monitorFpsText.Trim(), out var v) ? v : _monitorFps;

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

    public Task ActiveMonitorTask => _monitorTask ?? Task.CompletedTask;

    public void OnActivated()
    {
        OnPropertyChanged(nameof(CurrentTargetSummary));
        UpdateTargetChangedNotice();
    }

    public void OnDeactivated()
    {
        StopMonitoring();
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
        if (Volatile.Read(ref _disposed) != 0 || IsMonitoring || IsCapturing)
            return;

        var snapshot = _connection.GetSnapshot();
        if (string.IsNullOrWhiteSpace(snapshot.AdbPath) || string.IsNullOrWhiteSpace(snapshot.Address))
        {
            CaptureStatus = "请先配置 ADB 路径与设备地址。";
            return;
        }

        CommitMonitorFpsText();

        long generation;
        CancellationTokenSource cts;
        lock (_monitorGate)
        {
            CancelAndDisposeCtsLocked();
            generation = ++_monitorGeneration;
            cts = new CancellationTokenSource();
            _monitorCts = cts;
            _lockedAdbPath = snapshot.AdbPath;
            _lockedAddress = snapshot.Address;
        }

        LockedTargetSummary = snapshot.Address;
        TargetChangedNotice = "";
        IsMonitoring = true;
        CaptureStatus = "连接中...";
        _monitorTask = Task.Run(() => RunMonitorLoopAsync(generation, snapshot, cts.Token));
    }

    public void StopMonitoring()
    {
        lock (_monitorGate)
        {
            _monitorGeneration++;
            CancelAndDisposeCtsLocked();
            _lockedAdbPath = "";
            _lockedAddress = "";
        }

        LockedTargetSummary = "";
        TargetChangedNotice = "";
        IsMonitoring = false;
    }

    private async Task RunMonitorLoopAsync(long generation, DeviceConnectionSnapshot snapshot, CancellationToken ct)
    {
        bool IsCurrentGeneration() => Volatile.Read(ref _monitorGeneration) == generation;

        try
        {
            var opts = await _connectOptionsBuilder.BuildAsync(snapshot, ensureTcpConnected: true, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || !IsCurrentGeneration())
                return;

            using var session = _sessionFactory();
            var ok = await session.ConnectControllerAsync(opts, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || !IsCurrentGeneration())
                return;

            if (!ok)
            {
                _dispatcher.Invoke(() =>
                {
                    if (!IsCurrentGeneration()) return;
                    CaptureStatus = "监测启动失败：无法连接设备。";
                });
                return;
            }

            var fpsWindowSw = Stopwatch.StartNew();
            long fpsWindowFrames = 0;
            double measuredFps = 0;

            while (!ct.IsCancellationRequested && IsCurrentGeneration())
            {
                var tickSw = Stopwatch.StartNew();
                var targetFps = Math.Clamp(MonitorFps, MinMonitorFps, MaxMonitorFps);
                var frame = await session.CaptureScreenAsync(ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || !IsCurrentGeneration())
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
                        if (ct.IsCancellationRequested || !IsCurrentGeneration()) return;
                        UpdateCapturedBitmap(frame);
                        CaptureStatus = $"{frame.Width}×{frame.Height} / {actualFps:F1} FPS";
                    });
                }
                else
                {
                    _dispatcher.Invoke(() =>
                    {
                        if (ct.IsCancellationRequested || !IsCurrentGeneration()) return;
                        CaptureStatus = "监测中等待画面帧...";
                    });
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
            // Expected when monitoring stops or tool deactivates.
        }
        catch (Exception ex)
        {
            _dispatcher.Invoke(() =>
            {
                if (!IsCurrentGeneration()) return;
                CaptureStatus = $"监测异常：{ex.Message}";
            });
        }
        finally
        {
            _dispatcher.Invoke(() =>
            {
                if (!IsCurrentGeneration())
                    return;

                lock (_monitorGate)
                {
                    if (_monitorGeneration != generation)
                        return;
                    CancelAndDisposeCtsLocked();
                    _lockedAdbPath = "";
                    _lockedAddress = "";
                }

                LockedTargetSummary = "";
                TargetChangedNotice = "";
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
        if (Volatile.Read(ref _disposed) != 0 || IsMonitoring || IsCapturing)
            return;

        var snapshot = _connection.GetSnapshot();
        if (string.IsNullOrWhiteSpace(snapshot.AdbPath) || string.IsNullOrWhiteSpace(snapshot.Address))
        {
            CaptureStatus = "请先配置 ADB 路径与设备地址。";
            return;
        }

        IsCapturing = true;
        CaptureStatus = "连接中...";

        try
        {
            var sw = Stopwatch.StartNew();
            var frame = await Task.Run(async () =>
            {
                var opts = await _connectOptionsBuilder.BuildAsync(snapshot, ensureTcpConnected: true, CancellationToken.None).ConfigureAwait(false);
                using var session = _sessionFactory();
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

    private void UpdateCapturedBitmap(MaaImageFrame frame)
    {
        var format = frame.Channels == 4 ? PixelFormats.Bgra32 : PixelFormats.Bgr24;
        var existing = _capturedImage;
        if (existing is not null &&
            existing.CheckAccess() &&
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

    private void OnConnectionChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        if (_dispatcher.CheckAccess())
            HandleConnectionChangedOnUi();
        else
            _dispatcher.BeginInvoke(HandleConnectionChangedOnUi);
    }

    private void HandleConnectionChangedOnUi()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        OnPropertyChanged(nameof(CurrentTargetSummary));
        UpdateTargetChangedNotice();
    }

    private void UpdateTargetChangedNotice()
    {
        if (!IsMonitoring)
        {
            TargetChangedNotice = "";
            return;
        }

        string lockedAdb;
        string lockedAddr;
        lock (_monitorGate)
        {
            lockedAdb = _lockedAdbPath;
            lockedAddr = _lockedAddress;
        }

        if (string.IsNullOrEmpty(lockedAddr) && string.IsNullOrEmpty(lockedAdb))
        {
            TargetChangedNotice = "";
            return;
        }

        var currentAdb = (_connection.AdbPath ?? "").Trim();
        var currentAddr = (_connection.Address ?? "").Trim();
        var changed = !string.Equals(lockedAddr, currentAddr, StringComparison.OrdinalIgnoreCase) ||
                      !string.Equals(lockedAdb, currentAdb, StringComparison.OrdinalIgnoreCase);

        if (!changed)
        {
            TargetChangedNotice = "";
            return;
        }

        var nextDisplay = string.IsNullOrWhiteSpace(currentAddr) ? "未配置" : currentAddr;
        TargetChangedNotice = $"当前监测已锁定旧目标（{lockedAddr}），配置已切换为「{nextDisplay}」，重新开始监测后生效。";
    }

    private void CancelAndDisposeCtsLocked()
    {
        var cts = _monitorCts;
        _monitorCts = null;
        if (cts is null)
            return;

        try { cts.Cancel(); } catch { }
        try { cts.Dispose(); } catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _connection.ConnectionChanged -= OnConnectionChanged;
        StopMonitoring();
    }
}

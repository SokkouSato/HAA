using System.Globalization;

namespace Haa.Core.Maa;

public sealed record StageTimingRecord(
    string RunId,
    string Stage,
    double DurationMs,
    bool Ok,
    string Detail = "")
{
    public string ToTelemetryLine()
    {
        var ms = DurationMs.ToString("0.00", CultureInfo.InvariantCulture);
        var ok = Ok ? "true" : "false";
        return string.IsNullOrEmpty(Detail)
            ? $"[Telemetry] runId={RunId} stage={Stage} durationMs={ms} ok={ok}"
            : $"[Telemetry] runId={RunId} stage={Stage} durationMs={ms} ok={ok} detail={Detail}";
    }
}

public sealed record MaaImageFrame(
    int Width,
    int Height,
    int Channels,
    byte[] RawBgrData)
{
    /// <summary>
    /// Fast nearest-neighbor CPU downscale for lightweight UI log thumbnails without touching disk.
    /// </summary>
    public MaaImageFrame Downscale(int maxWidth)
    {
        if (maxWidth <= 0 || Width <= maxWidth || Height <= 0 || Channels <= 0 || RawBgrData.Length == 0)
            return this;

        var dstW = maxWidth;
        var dstH = Math.Max(1, (int)Math.Round(Height * (dstW / (double)Width)));
        var dst = new byte[checked(dstW * dstH * Channels)];
        var srcStride = Width * Channels;
        var dstStride = dstW * Channels;

        for (int y = 0; y < dstH; y++)
        {
            var srcY = Math.Min(Height - 1, (int)((long)y * Height / dstH));
            var srcRow = srcY * srcStride;
            var dstRow = y * dstStride;
            for (int x = 0; x < dstW; x++)
            {
                var srcX = Math.Min(Width - 1, (int)((long)x * Width / dstW));
                var srcIdx = srcRow + srcX * Channels;
                var dstIdx = dstRow + x * Channels;
                for (int c = 0; c < Channels; c++)
                    dst[dstIdx + c] = RawBgrData[srcIdx + c];
            }
        }

        return new MaaImageFrame(dstW, dstH, Channels, dst);
    }
}

public sealed record MaaConnectOptions(
    string AdbPath,
    string Address,
    ulong ScreencapMethods = MaaAdbScreencapMethods.Default,
    ulong InputMethods = MaaAdbInputMethods.Default,
    string ConfigJson = "{}",
    string AgentBinaryPath = "",
    int DisplayShortSide = 720,
    bool DisplayRaw = false,
    TimeSpan? Timeout = null);

public sealed record MaaTaskRunResult(
    bool Succeeded,
    MaaStatus Status,
    string Message = "");

public sealed record MaaEventMessage(
    string Message,
    string DetailsJson);

public interface IMaaSession : IDisposable
{
    string FrameworkVersion { get; }
    bool IsConnected { get; }
    bool IsAgentConnected { get; }
    string RunId { get => ""; set { } }

    event Action<MaaEventMessage>? TaskerEvent;
    event Action<StageTimingRecord>? StageTimingRecorded { add { } remove { } }

    void ConfigureGlobal(string logDir, bool saveOnError, bool saveDraw);
    void ConfigureInference(string backend) { }
    Task<bool> LoadResourcesAsync(IReadOnlyList<string> bundlePaths, CancellationToken ct = default);
    Task<bool> ConnectControllerAsync(MaaConnectOptions options, CancellationToken ct = default);

    /// <summary>
    /// Creates an AgentClient listening on an ephemeral TCP port (or IPC identifier) and returns the identifier
    /// to pass to `agent/main.py <identifier>`.
    /// </summary>
    string PrepareAgentClient(bool useTcp = true, string? preferredIdentifier = null, int timeoutMs = 20000);

    /// <summary>
    /// Connects the prepared AgentClient to the spawned AgentServer and binds Resource/Controller/Tasker sinks.
    /// </summary>
    Task<bool> ConnectAgentAsync(TimeSpan timeout, CancellationToken ct = default);
    void DisconnectAgent();

    Task<MaaTaskRunResult> RunTaskAsync(string entry, string pipelineOverrideJson, CancellationToken ct = default);
    void PostStop();
    Task<MaaImageFrame?> CaptureScreenAsync(CancellationToken ct = default);
    /// <summary>
    /// Reads the controller's already-cached frame in memory (zero extra ADB screencap overhead)
    /// and optionally downscales it for card-log step thumbnails.
    /// </summary>
    MaaImageFrame? TryGetCachedFrame(int maxWidth = 320);
    (int Width, int Height)? GetResolution();
}

public interface IMaaRuntimeFactory
{
    IMaaSession CreateSession();
}

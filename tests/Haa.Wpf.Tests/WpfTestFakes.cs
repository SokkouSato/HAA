using Haa.Core.Emulator;
using Haa.Core.Maa;
using Haa.Core.Runner;
using Haa.Wpf.Infrastructure;

namespace Haa.Wpf.Tests;

public sealed class FakeDialogService : IDialogService
{
    public string? NextPickFile { get; set; }
    public string? NextSaveFile { get; set; }
    public bool NextConfirmResult { get; set; } = true;
    public string? NextPromptText { get; set; }
    public int ConfirmCallCount { get; private set; }
    public string LastClipboardText { get; private set; } = "";
    public List<(string Title, string Message, bool IsError, double? DurationSeconds)> Toasts { get; } = [];
    public int AnnouncementShowCount { get; private set; }
    public bool NextAnnouncementDoNotShowAgain { get; set; } = true;

    public string? PickFile(string title, string filter, string? initialDirectory = null) => NextPickFile;
    public string? SaveFile(string title, string filter, string defaultFileName) => NextSaveFile;

    public bool Confirm(string title, string message)
    {
        ConfirmCallCount++;
        return NextConfirmResult;
    }

    public void Alert(string title, string message, bool isError = false) { }
    public string? PromptText(string title, string label, string initialValue) => NextPromptText;
    public void CopyToClipboard(string text) => LastClipboardText = text;
    public void ShowImagePreview(System.Windows.Media.ImageSource image, string title) { }
    public void OpenFolder(string path) { }
    public void ShowToast(string title, string message, bool isError = false, bool systemNotify = true, double? durationSeconds = null)
        => Toasts.Add((title, message, isError, durationSeconds));
    public bool ShowAnnouncement(Haa.Core.Update.AnnouncementDocument document, bool requireScrollToBottom = true, bool initialChecked = false)
    {
        AnnouncementShowCount++;
        return NextAnnouncementDoNotShowAgain;
    }
}

public sealed class FakeEmulatorEnv : IEmulatorEnvironment
{
    public List<RunningProcessInfo> Processes { get; } = [];
    public HashSet<string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Func<string, IReadOnlyList<string>, CommandResult>? CommandHandler { get; set; }

    public IReadOnlyList<RunningProcessInfo> GetRunningProcesses() => Processes;
    public string? ReadRegistryString(bool localMachine, string subKey, string valueName) => null;
    public bool FileExists(string path) => Files.Contains(Path.GetFullPath(path));
    public bool DirectoryExists(string path) => false;
    public IEnumerable<string> EnumerateFiles(string directory, string searchPattern) => [];

    public Task<CommandResult> RunCommandAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct = default)
        => Task.FromResult(CommandHandler?.Invoke(fileName, arguments) ?? new CommandResult(1, "", ""));
}

public sealed class FakeSession : IMaaSession
{
    private int _captureCallCount;

    public string FrameworkVersion => "6.0.0-wpf-test";
    public bool IsConnected { get; private set; }
    public bool IsAgentConnected { get; private set; }
    public MaaImageFrame? NextFrame { get; set; }
    public int CaptureCallCount => Volatile.Read(ref _captureCallCount);
    public Func<MaaConnectOptions, CancellationToken, Task<bool>>? ConnectControllerHandler { get; set; }
    public Func<CancellationToken, Task<MaaImageFrame?>>? CaptureScreenHandler { get; set; }
    public Func<string, CancellationToken, Task<MaaTaskRunResult>>? RunTaskHandler { get; set; }
    public event Action<MaaEventMessage>? TaskerEvent;

    public void ResetCaptureCallCount() => Interlocked.Exchange(ref _captureCallCount, 0);

    public void ConfigureGlobal(string logDir, bool saveOnError, bool saveDraw) { }
    public Task<bool> LoadResourcesAsync(IReadOnlyList<string> bundlePaths, CancellationToken ct = default) => Task.FromResult(true);

    public async Task<bool> ConnectControllerAsync(MaaConnectOptions options, CancellationToken ct = default)
    {
        if (ConnectControllerHandler is not null)
        {
            var ok = await ConnectControllerHandler(options, ct).ConfigureAwait(false);
            IsConnected = ok;
            return ok;
        }

        IsConnected = true;
        return true;
    }

    public string PrepareAgentClient(bool useTcp = true, string? preferredIdentifier = null, int timeoutMs = 20000) => "45678";
    public Task<bool> ConnectAgentAsync(TimeSpan timeout, CancellationToken ct = default) { IsAgentConnected = true; return Task.FromResult(true); }
    public void DisconnectAgent() => IsAgentConnected = false;

    public Task<MaaTaskRunResult> RunTaskAsync(string entry, string pipelineOverrideJson, CancellationToken ct = default)
    {
        if (RunTaskHandler is not null)
            return RunTaskHandler(entry, ct);
        TaskerEvent?.Invoke(new MaaEventMessage("Tasker.Task.Succeeded", "{}"));
        return Task.FromResult(new MaaTaskRunResult(true, MaaStatus.Succeeded));
    }

    public void PostStop() { }

    public Task<MaaImageFrame?> CaptureScreenAsync(CancellationToken ct = default)
    {
        Interlocked.Increment(ref _captureCallCount);
        if (CaptureScreenHandler is not null)
            return CaptureScreenHandler(ct);
        return Task.FromResult(NextFrame);
    }

    public MaaImageFrame? TryGetCachedFrame(int maxWidth = 320) => NextFrame?.Downscale(maxWidth);
    public (int Width, int Height)? GetResolution() => (1280, 720);
    public void Dispose() { }
}

public sealed class FakeRuntimeFactory : IMaaRuntimeFactory
{
    private readonly Func<IMaaSession> _factory;

    public FakeRuntimeFactory(FakeSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        _factory = () => session;
    }

    public FakeRuntimeFactory(Func<IMaaSession> factory)
    {
        _factory = factory ?? throw new ArgumentNullException(nameof(factory));
    }

    public IMaaSession CreateSession() => _factory();
}

public sealed class NoopPostActionSystem : IPostActionSystem
{
    public Task CloseEmulatorAsync(string? emulatorPath, CancellationToken ct = default) => Task.CompletedTask;
    public Task LaunchProgramAsync(string programPath, string arguments, CancellationToken ct = default) => Task.CompletedTask;
    public Task SwitchAndRunProfileAsync(string profileId, CancellationToken ct = default) => Task.CompletedTask;
    public Task CloseSoftwareAsync(CancellationToken ct = default) => Task.CompletedTask;
    public Task ShutdownSystemAsync(CancellationToken ct = default) => Task.CompletedTask;
}

public sealed class FakeAgentLauncher : IAgentProcessLauncher
{
    private sealed class Handle : IAgentProcessHandle
    {
        public bool HasExited => true;
        public Task<bool> WaitForExitAsync(TimeSpan timeout) => Task.FromResult(true);
        public void KillTree() { }
        public void Dispose() { }
    }

    public IAgentProcessHandle Start(string pythonExe, string agentScriptPath, string identifier, string workingDirectory, Action<string, bool> onOutputLine)
        => new Handle();
}

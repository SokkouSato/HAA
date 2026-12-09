using System.Diagnostics;
using Haa.Core.Config;

namespace Haa.Core.Runner;

public interface IPostActionSystem
{
    Task CloseEmulatorAsync(string? emulatorPath, CancellationToken ct = default);
    Task LaunchProgramAsync(string programPath, string arguments, CancellationToken ct = default);
    Task SwitchAndRunProfileAsync(string profileId, CancellationToken ct = default);
    Task CloseSoftwareAsync(CancellationToken ct = default);
    Task ShutdownSystemAsync(CancellationToken ct = default);
}

public sealed class DefaultPostActionSystem : IPostActionSystem
{
    public Func<string, Task>? OnSwitchProfile { get; init; }
    public Action? OnCloseSoftware { get; init; }

    public Task CloseEmulatorAsync(string? emulatorPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(emulatorPath))
            return Task.CompletedTask;

        var procName = Path.GetFileNameWithoutExtension(emulatorPath);
        if (string.IsNullOrWhiteSpace(procName))
            return Task.CompletedTask;

        foreach (var p in Process.GetProcessesByName(procName))
        {
            try
            {
                if (!p.HasExited)
                    p.CloseMainWindow();
            }
            catch { }
            finally { p.Dispose(); }
        }
        return Task.CompletedTask;
    }

    public Task LaunchProgramAsync(string programPath, string arguments, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(programPath) || !File.Exists(programPath))
            return Task.CompletedTask;

        Process.Start(new ProcessStartInfo
        {
            FileName = programPath,
            Arguments = arguments ?? "",
            UseShellExecute = true
        });
        return Task.CompletedTask;
    }

    public Task SwitchAndRunProfileAsync(string profileId, CancellationToken ct = default)
        => OnSwitchProfile is not null ? OnSwitchProfile(profileId) : Task.CompletedTask;

    public Task CloseSoftwareAsync(CancellationToken ct = default)
    {
        OnCloseSoftware?.Invoke();
        return Task.CompletedTask;
    }

    public Task ShutdownSystemAsync(CancellationToken ct = default)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = "shutdown",
            Arguments = "/s /t 60 /c \"HAA 任务已完成，系统将在 60 秒后关机\"",
            UseShellExecute = false,
            CreateNoWindow = true
        });
        return Task.CompletedTask;
    }
}

/// <summary>
/// Enforces the HAA post-action combination & mutual-exclusion rules:
/// - CloseController and RunProgram can be combined freely with each other and with an ExitMode.
/// - Setting "None" (DoNothing) clears all checkboxes and sets ExitMode = None.
/// - RunOther / CloseSoftware / Shutdown are mutually exclusive within ExitMode.
/// - SkipOnError suppresses execution when the run ended with errors or user stop.
/// </summary>
public static class PostActionPolicy
{
    public static bool IsDoNothing(PostActionConfig cfg)
        => !cfg.CloseController && !cfg.RunProgram && cfg.ExitMode == PostActionExitMode.None;

    public static void SetDoNothing(PostActionConfig cfg)
    {
        cfg.CloseController = false;
        cfg.RunProgram = false;
        cfg.ExitMode = PostActionExitMode.None;
    }

    public static void SetExitMode(PostActionConfig cfg, PostActionExitMode mode)
    {
        cfg.ExitMode = mode;
    }

    public static async Task<IReadOnlyList<string>> ExecuteAsync(
        PostActionConfig cfg,
        string? emulatorPath,
        bool runSucceeded,
        IPostActionSystem system,
        CancellationToken ct = default)
    {
        var executed = new List<string>();
        if (IsDoNothing(cfg))
            return executed;

        if (!runSucceeded && cfg.SkipOnError)
            return executed;

        if (cfg.CloseController)
        {
            await system.CloseEmulatorAsync(emulatorPath, ct);
            executed.Add("close_controller");
        }

        if (cfg.RunProgram && !string.IsNullOrWhiteSpace(cfg.ProgramPath))
        {
            await system.LaunchProgramAsync(cfg.ProgramPath, cfg.ProgramArgs, ct);
            executed.Add("run_program");
        }

        switch (cfg.ExitMode)
        {
            case PostActionExitMode.RunOther when !string.IsNullOrWhiteSpace(cfg.OtherProfileId):
                await system.SwitchAndRunProfileAsync(cfg.OtherProfileId, ct);
                executed.Add("run_other");
                break;
            case PostActionExitMode.CloseSoftware:
                await system.CloseSoftwareAsync(ct);
                executed.Add("close_software");
                break;
            case PostActionExitMode.Shutdown:
                await system.ShutdownSystemAsync(ct);
                executed.Add("shutdown");
                break;
        }

        return executed;
    }
}

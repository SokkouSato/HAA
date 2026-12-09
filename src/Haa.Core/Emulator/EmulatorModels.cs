using System.Diagnostics;
using Microsoft.Win32;

namespace Haa.Core.Emulator;

public sealed record DiscoveredDevice(
    string Name,
    string AdbPath,
    string Address,
    string EmulatorType,
    string EmulatorPath,
    string Source,
    bool IsOnline,
    int? LdIndex = null);

public sealed record RunningProcessInfo(
    int Pid,
    string ProcessName,
    string ExecutablePath);

public sealed record CommandResult(
    int ExitCode,
    string StdOut,
    string StdErr,
    bool TimedOut = false);

public interface IEmulatorEnvironment
{
    IReadOnlyList<RunningProcessInfo> GetRunningProcesses();
    string? ReadRegistryString(bool localMachine, string subKey, string valueName);
    bool FileExists(string path);
    bool DirectoryExists(string path);
    IEnumerable<string> EnumerateFiles(string directory, string searchPattern);
    Task<CommandResult> RunCommandAsync(string fileName, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct = default);
}

public sealed class WindowsEmulatorEnvironment : IEmulatorEnvironment
{
    public IReadOnlyList<RunningProcessInfo> GetRunningProcesses()
    {
        var list = new List<RunningProcessInfo>();
        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                var name = proc.ProcessName;
                if (!IsEmulatorProcessName(name))
                    continue;
                var exe = proc.MainModule?.FileName;
                if (!string.IsNullOrWhiteSpace(exe))
                    list.Add(new RunningProcessInfo(proc.Id, name, exe));
            }
            catch
            {
                // Protected/elevated processes may throw AccessDenied; skip cleanly.
            }
            finally
            {
                proc.Dispose();
            }
        }
        return list;
    }

    private static bool IsEmulatorProcessName(string name)
    {
        return name.Equals("dnplayer", StringComparison.OrdinalIgnoreCase)
            || name.Equals("MuMuPlayer", StringComparison.OrdinalIgnoreCase)
            || name.Equals("MuMuNxDevice", StringComparison.OrdinalIgnoreCase)
            || name.Equals("MuMuVMMHeadless", StringComparison.OrdinalIgnoreCase)
            || name.Equals("HD-Player", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Nox", StringComparison.OrdinalIgnoreCase)
            || name.Equals("MEmu", StringComparison.OrdinalIgnoreCase);
    }

    public string? ReadRegistryString(bool localMachine, string subKey, string valueName)
    {
        try
        {
            using var root = localMachine ? Registry.LocalMachine : Registry.CurrentUser;
            using var key = root.OpenSubKey(subKey);
            return key?.GetValue(valueName)?.ToString();
        }
        catch
        {
            return null;
        }
    }

    public bool FileExists(string path) => !string.IsNullOrWhiteSpace(path) && File.Exists(path);
    public bool DirectoryExists(string path) => !string.IsNullOrWhiteSpace(path) && Directory.Exists(path);

    public IEnumerable<string> EnumerateFiles(string directory, string searchPattern)
    {
        if (!Directory.Exists(directory))
            return [];
        try
        {
            return Directory.EnumerateFiles(directory, searchPattern);
        }
        catch
        {
            return [];
        }
    }

    public async Task<CommandResult> RunCommandAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in arguments)
                psi.ArgumentList.Add(arg);

            using var proc = Process.Start(psi);
            if (proc is null)
                return new CommandResult(-1, "", "Failed to start process");

            var outTask = proc.StandardOutput.ReadToEndAsync(ct);
            var errTask = proc.StandardError.ReadToEndAsync(ct);

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            linked.CancelAfter(timeout);

            try
            {
                await proc.WaitForExitAsync(linked.Token);
                return new CommandResult(proc.ExitCode, await outTask, await errTask, TimedOut: false);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return new CommandResult(-1, "", "Timed out", TimedOut: !ct.IsCancellationRequested);
            }
        }
        catch (Exception ex)
        {
            return new CommandResult(-1, "", ex.Message);
        }
    }
}

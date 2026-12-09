using System.Diagnostics;
using Haa.Core.Maa;
using Haa.Core.Runner;

namespace Haa.Core.Tests;

public static class NativeMaaSmokeTests
{
    public static void Register(TestRunner runner, string repoRoot)
    {
        var maaBinDir = Path.Combine(repoRoot, ".venv", "Lib", "site-packages", "maa", "bin");
        var pythonExe = Path.Combine(repoRoot, ".venv", "Scripts", "python.exe");
        var agentScript = Path.Combine(repoRoot, "src", "agent", "main.py");
        var baseResource = Path.Combine(repoRoot, "assets", "resource", "base");

        runner.AddAsync("NativeMaa.Smoke_LoadsRealFrameworkResourceAndConnectsPythonAgent", async () =>
        {
            Assert.True(Directory.Exists(maaBinDir), $"Missing native MaaFramework bin dir: {maaBinDir}");
            Assert.True(File.Exists(pythonExe), $"Missing Python venv: {pythonExe}");
            Assert.True(File.Exists(agentScript), $"Missing agent/main.py: {agentScript}");

            MaaNative.RegisterNativeSearchPaths(maaBinDir);

            using var session = new NativeMaaSession();
            var version = session.FrameworkVersion;
            Assert.False(string.IsNullOrWhiteSpace(version), "MaaVersion returned empty.");
            Console.WriteLine($"    [INFO] Native MaaFramework version: {version}");

            // Load real assets/resource/base bundle
            var swRes = Stopwatch.StartNew();
            var loaded = await session.LoadResourcesAsync([baseResource]);
            swRes.Stop();
            Assert.True(loaded, "Failed to load real assets/resource/base into MaaResource.");
            Console.WriteLine($"    [INFO] MaaResource loaded base bundle in {swRes.ElapsedMilliseconds} ms");

            // Prepare AgentClient (TCP ephemeral port) and launch real src/agent/main.py
            var swAgent = Stopwatch.StartNew();
            var identifier = session.PrepareAgentClient(useTcp: true, timeoutMs: 15000);
            Assert.False(string.IsNullOrWhiteSpace(identifier));

            var agentLines = new List<string>();
            var launcher = new DefaultAgentProcessLauncher();
            using var agentProc = launcher.Start(
                pythonExe,
                agentScript,
                identifier,
                repoRoot,
                (line, _) => { lock (agentLines) agentLines.Add(line); });

            var connected = await session.ConnectAgentAsync(TimeSpan.FromSeconds(15));
            swAgent.Stop();
            Assert.True(connected, $"Failed to connect to Python Agent (id={identifier}). Output:\n{string.Join("\n", agentLines)}");
            Assert.True(session.IsAgentConnected, "IsAgentConnected should be true after handshake.");
            Console.WriteLine($"    [INFO] Real Python Agent handshake succeeded in {swAgent.ElapsedMilliseconds} ms (port={identifier})");

            // Assert zero ERROR lines during clean startup!
            lock (agentLines)
            {
                var errors = agentLines.Where(l => l.Contains("| ERROR", StringComparison.OrdinalIgnoreCase)).ToList();
                Assert.Equal(0, errors.Count, "Unexpected startup ERROR logs in Agent:\n" + string.Join("\n", errors));
            }

            session.DisconnectAgent();
            var exited = await agentProc.WaitForExitAsync(TimeSpan.FromSeconds(3));
            if (!exited)
                agentProc.KillTree();
        });
    }
}

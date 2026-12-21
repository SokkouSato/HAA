using Haa.Core;
using Haa.Core.Tests;

var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
if (!Directory.Exists(Path.Combine(repoRoot, "assets")))
{
    repoRoot = Directory.GetCurrentDirectory();
}

var runner = new TestRunner();

runner.Add("CoreInfo.ProductName_IsHAA", () =>
{
    Assert.Equal("HAA", HaaCoreInfo.ProductName);
    Assert.Equal("2.2.0-canary.1", HaaCoreInfo.ArchitectureVersion);
});

InterfaceTests.Register(runner, repoRoot);
ConfigTests.Register(runner, repoRoot);
EmulatorTests.Register(runner);
RunnerTests.Register(runner, repoRoot);
UpdateTests.Register(runner);
FormationTests.Register(runner, repoRoot);
ToolboxFoundationServicesTests.Register(runner);
HeartpickCatalogTests.Register(runner);
HeartpickEngineTests.Register(runner);
HeartpickCompatibilityTests.Register(runner);
MaaConnectOptionsBuilderTests.Register(runner);
NativeMaaSmokeTests.Register(runner, repoRoot);

return await runner.RunAsync();

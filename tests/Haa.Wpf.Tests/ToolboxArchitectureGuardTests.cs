using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haa.Core.Config;
using Haa.Core.Emulator;
using Haa.Core.Interface;
using Haa.Core.Maa;
using Haa.Core.Runner;
using Haa.Core.Update;
using Haa.Wpf.Infrastructure;
using Haa.Wpf.Tools;
using Haa.Wpf.ViewModels;
using Haa.Wpf.ViewModels.Tools;

namespace Haa.Wpf.Tests;

public static class ToolboxArchitectureGuardTests
{
    private static readonly HashSet<Type> ForbiddenCoreTypes =
    [
        typeof(ConfigStore),
        typeof(HaaConfig),
        typeof(HaaProfile),
        typeof(TaskRunner),
        typeof(ScheduledTaskService),
        typeof(MainViewModel),
        typeof(TaskQueueViewModel),
        typeof(SettingsViewModel),
        typeof(CopilotViewModel),
        typeof(ConnectionViewModel),
    ];

    public static void Register(TestRunner runner, string repoRoot, InterfaceDocument interfaceDoc)
    {
        runner.Add("ArchitectureGuard.L1_ToolboxToolsAndHostContext_NeverReferenceForbiddenCoreTypes", () =>
        {
            var assembly = typeof(ToolboxViewModel).Assembly;
            var toolTypes = assembly
                .GetTypes()
                .Where(t => typeof(IToolboxTool).IsAssignableFrom(t) && t.IsClass && !t.IsAbstract)
                .OrderBy(t => t.FullName, StringComparer.Ordinal)
                .ToList();

            Assert.True(toolTypes.Count >= 2, $"Expected at least 2 IToolboxTool implementations, found {toolTypes.Count}.");
            Assert.True(toolTypes.Contains(typeof(LiveMonitorToolViewModel)), "LiveMonitorToolViewModel must implement IToolboxTool.");
            Assert.True(toolTypes.Contains(typeof(DebugCleanupToolViewModel)), "DebugCleanupToolViewModel must implement IToolboxTool.");

            var violations = new List<string>();

            foreach (var toolType in toolTypes)
            {
                InspectTypeMembersAndNested(toolType, toolType.Name, violations);
            }

            // Also verify ToolHostContext itself and every interface it exposes never leaks any forbidden core type.
            InspectTypeMembersAndNested(typeof(ToolHostContext), nameof(ToolHostContext), violations);
            InspectExposedInterfacesOfHostContext(typeof(ToolHostContext), violations);

            Assert.True(
                violations.Count == 0,
                "L1 static reflection architecture guard violations detected:\n  - " + string.Join("\n  - ", violations));
        });

        runner.AddAsync("ArchitectureGuard.L2_ToolboxRuntimeZeroInterference_PreservesAllCoreSnapshots", async () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"haa-l2-guard-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                var dialogs = new FakeDialogService();
                var env = new FakeEmulatorEnv();
                var session = new FakeSession
                {
                    NextFrame = new MaaImageFrame(16, 9, 3, new byte[16 * 9 * 3])
                };
                var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
                var discovery = new EmulatorDiscovery(env);
                var runtimeFactory = new FakeRuntimeFactory(session);
                var taskRunner = new TaskRunner(tempDir, runtimeFactory, discovery, postActionSystem: new NoopPostActionSystem());
                var updateSvc = new UpdateService(tempDir, "2.0.0");

                using var vm = new MainViewModel(
                    tempDir,
                    configStore,
                    interfaceDoc,
                    discovery,
                    runtimeFactory,
                    taskRunner,
                    updateSvc,
                    new ImmediateDispatcher(),
                    dialogs);

                // Configure realistic core state before capturing baseline snapshots
                vm.Connection.AdbPath = @"C:\adb.exe";
                vm.Connection.Address = "127.0.0.1:16384";
                vm.Connection.PresetName = "MuMu";
                vm.Settings.LogRetentionDays = 7;
                vm.Settings.ScheduleSlots[0].Enabled = true;
                vm.Settings.ScheduleSlots[0].HourText = "08";
                vm.Settings.ScheduleSlots[0].MinuteText = "30";

                // Seed debug/logs files so DebugCleanupToolViewModel genuinely performs disk cleanup
                var debugDir = Path.Combine(tempDir, "debug");
                var logsDir = Path.Combine(tempDir, "logs");
                Directory.CreateDirectory(debugDir);
                Directory.CreateDirectory(logsDir);
                var oldPng = Path.Combine(debugDir, "old_capture.png");
                var oldLog = Path.Combine(logsDir, "old_run.log");
                File.WriteAllBytes(oldPng, new byte[256]);
                File.WriteAllText(oldLog, "legacy log entry");
                var oldUtc = DateTime.UtcNow.AddDays(-10);
                File.SetLastWriteTimeUtc(oldPng, oldUtc);
                File.SetLastWriteTimeUtc(oldLog, oldUtc);

                // Persist clean baseline to disk
                configStore.SaveNow();
                Assert.False(configStore.HasUnsavedChanges, "Baseline ConfigStore should have no unsaved changes.");
                var baselineRevision = configStore.LatestRevision;

                var baseline = CaptureCoreSnapshots(configStore, interfaceDoc, vm);
                Assert.True(baseline.HaaJsonRawBytes.Length > 0, "haa.json baseline must exist on disk.");
                Assert.True(baseline.CompiledTasksJson.Length > 2, "Compiled tasks baseline must be non-empty.");

                // Exercise EVERY registered descriptor in Toolbox.Descriptors
                Assert.True(vm.Toolbox.Descriptors.Count >= 2, "Expected built-in toolbox descriptors.");
                foreach (var descriptor in vm.Toolbox.Descriptors)
                {
                    Assert.True(vm.Toolbox.SelectTool(descriptor.Id), $"Failed to select tool '{descriptor.Id}'.");
                    vm.Toolbox.SetHostTabActive(true);

                    var currentTool = vm.Toolbox.CurrentTool;
                    Assert.NotNull(currentTool, $"CurrentTool should be instantiated for '{descriptor.Id}'.");
                    Assert.Equal(descriptor.Id, currentTool!.ToolId);

                    if (currentTool is LiveMonitorToolViewModel monitor)
                    {
                        // Boundary FPS changes
                        monitor.MonitorFpsText = "0";
                        monitor.CommitMonitorFpsText();
                        Assert.Equal(LiveMonitorToolViewModel.MinMonitorFps, monitor.MonitorFps);

                        monitor.MonitorFpsText = "99";
                        monitor.CommitMonitorFpsText();
                        Assert.Equal(LiveMonitorToolViewModel.MaxMonitorFps, monitor.MonitorFps);

                        monitor.MonitorFps = 20;

                        // Normal monitoring stream
                        monitor.StartMonitoring();
                        var sw = System.Diagnostics.Stopwatch.StartNew();
                        while (monitor.CapturedImage is null && sw.ElapsedMilliseconds < 2000)
                            await Task.Delay(15);
                        Assert.NotNull(monitor.CapturedImage, $"LiveMonitor failed to capture frame: {monitor.CaptureStatus}");
                        monitor.StopMonitoring();
                        await monitor.ActiveMonitorTask.WaitAsync(TimeSpan.FromSeconds(2));

                        // Single-frame exception path
                        session.CaptureScreenHandler = _ => throw new InvalidOperationException("simulated single-frame error");
                        await monitor.CaptureScreenshotAsync();
                        Assert.False(monitor.IsCapturing);
                        Assert.Contains("截屏异常", monitor.CaptureStatus);

                        // Single-frame null path
                        session.CaptureScreenHandler = _ => Task.FromResult<MaaImageFrame?>(null);
                        await monitor.CaptureScreenshotAsync();
                        Assert.False(monitor.IsCapturing);
                        Assert.Contains("截屏失败", monitor.CaptureStatus);

                        session.CaptureScreenHandler = null;
                    }
                    else if (currentTool is DebugCleanupToolViewModel cleanup)
                    {
                        // Boundary & temporary overrides (must NOT mutate global haa.json)
                        cleanup.OverrideRetentionDays = 0;
                        Assert.Equal(DebugRetentionPolicyService.MinLogRetentionDays, cleanup.OverrideRetentionDays);
                        cleanup.OverrideRetentionDays = 999;
                        Assert.Equal(DebugRetentionPolicyService.MaxLogRetentionDays, cleanup.OverrideRetentionDays);
                        cleanup.OverrideRetentionDays = 1;
                        cleanup.OverrideMaxImages = 10;

                        await cleanup.CleanDebugNowAsync();
                        Assert.False(File.Exists(oldPng), "Temporary override cleanup should delete 10-day-old png.");
                        Assert.False(File.Exists(oldLog), "Temporary override cleanup should delete 10-day-old log.");

                        await cleanup.RefreshStatsAsync();
                        cleanup.ResetToDefaults();
                    }

                    vm.Toolbox.SetHostTabActive(false);
                }

                // Explicitly dispose Toolbox and verify zero pending or flushed config mutations
                vm.Toolbox.Dispose();
                await configStore.WaitForFlushAsync(TimeSpan.FromSeconds(2));
                Assert.Equal(baselineRevision, configStore.LatestRevision, "Toolbox operations must never schedule or trigger ConfigStore saves.");
                Assert.False(configStore.HasUnsavedChanges, "Toolbox operations must never leave dirty ConfigStore state.");

                var after = CaptureCoreSnapshots(configStore, interfaceDoc, vm);

                // Byte-for-byte 100% identity assertions across all 4 snapshots
                Assert.True(
                    baseline.HaaJsonRawBytes.SequenceEqual(after.HaaJsonRawBytes),
                    "L2 violation: haa.json raw file bytes changed after Toolbox tool execution!");
                Assert.Equal(
                    baseline.HaaJsonNormalized,
                    after.HaaJsonNormalized,
                    "L2 violation: normalized haa.json text changed after Toolbox tool execution!");
                Assert.Equal(
                    baseline.CompiledTasksJson,
                    after.CompiledTasksJson,
                    "L2 violation: OptionCompiler output for enabled tasks changed after Toolbox tool execution!");
                Assert.Equal(
                    baseline.ConnectionSnapshotJson,
                    after.ConnectionSnapshotJson,
                    "L2 violation: Connection configuration snapshot changed after Toolbox tool execution!");
                Assert.Equal(
                    baseline.ScheduleSnapshotJson,
                    after.ScheduleSnapshotJson,
                    "L2 violation: Schedule configuration snapshot changed after Toolbox tool execution!");
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
            }
        });

        runner.Add("ArchitectureGuard.L3_BuiltInToolboxDescriptors_AreRegisteredInFrDpMatrix", () =>
        {
            var matrixPath = Path.Combine(repoRoot, "docs", "architecture", "fr_dp_matrix.json");
            Assert.True(File.Exists(matrixPath), $"FR-DP matrix file not found at '{matrixPath}'.");

            using var doc = JsonDocument.Parse(File.ReadAllText(matrixPath, Encoding.UTF8));
            var itemsProp = doc.RootElement.GetProperty("items");
            Assert.Equal(JsonValueKind.Array, itemsProp.ValueKind);

            var matrixById = new Dictionary<string, (string Kind, string Fr, string Dp)>(StringComparer.Ordinal);
            foreach (var item in itemsProp.EnumerateArray())
            {
                var id = item.GetProperty("id").GetString() ?? "";
                var kind = item.GetProperty("kind").GetString() ?? "";
                var fr = item.GetProperty("fr").GetString() ?? "";
                var dp = item.GetProperty("dp").GetString() ?? "";
                Assert.False(string.IsNullOrWhiteSpace(id), "FR-DP matrix contains an entry with empty id.");
                Assert.True(matrixById.TryAdd(id, (kind, fr, dp)), $"Duplicate id '{id}' in fr_dp_matrix.json.");
            }

            var builtInDescriptors = ToolboxViewModel.CreateBuiltInDescriptors();
            Assert.True(builtInDescriptors.Count >= 2, "Expected at least 2 built-in Toolbox descriptors.");

            var seenDescriptorIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var descriptor in builtInDescriptors)
            {
                Assert.True(
                    seenDescriptorIds.Add(descriptor.Id),
                    $"Duplicate built-in descriptor Id '{descriptor.Id}'.");

                Assert.True(
                    matrixById.TryGetValue(descriptor.Id, out var entry),
                    $"L3 violation: Built-in tool '{descriptor.Id}' is missing from docs/architecture/fr_dp_matrix.json.");
                Assert.Equal(
                    "tool",
                    entry.Kind,
                    $"L3 violation: Built-in tool '{descriptor.Id}' must have kind == \"tool\" in fr_dp_matrix.json, got '{entry.Kind}'.");
                Assert.False(string.IsNullOrWhiteSpace(entry.Fr), $"L3 violation: Built-in tool '{descriptor.Id}' has empty FR in fr_dp_matrix.json.");
                Assert.False(string.IsNullOrWhiteSpace(entry.Dp), $"L3 violation: Built-in tool '{descriptor.Id}' has empty DP in fr_dp_matrix.json.");
            }
        });
    }

    private sealed record CoreBaselineSnapshots(
        byte[] HaaJsonRawBytes,
        string HaaJsonNormalized,
        string CompiledTasksJson,
        string ConnectionSnapshotJson,
        string ScheduleSnapshotJson);

    private static CoreBaselineSnapshots CaptureCoreSnapshots(
        ConfigStore configStore,
        InterfaceDocument interfaceDoc,
        MainViewModel vm)
    {
        var rawBytes = File.ReadAllBytes(configStore.ConfigPath);
        var rawText = Encoding.UTF8.GetString(rawBytes);
        var normalizedNode = JsonNode.Parse(rawText) ?? throw new InvalidOperationException("Invalid haa.json content.");
        var normalizedText = normalizedNode.ToJsonString(ConfigStore.SerializerOptions);

        var compiledList = new JsonArray();
        int taskIndex = 0;
        foreach (var taskVm in vm.TaskQueue.Tasks.Where(t => t.IsEnabled))
        {
            var compiled = OptionCompiler.CompileTaskOverride(interfaceDoc, taskVm.Model.Entry, taskVm.Model.Options);
            compiledList.Add(new JsonObject
            {
                ["index"] = taskIndex++,
                ["name"] = taskVm.Model.Name,
                ["entry"] = taskVm.Model.Entry,
                ["pipeline"] = OptionCompiler.ToPipelineJson(compiled.PipelineOverride),
                ["errors"] = new JsonArray(compiled.ValidationErrors.Select(e => JsonValue.Create(e)).ToArray())
            });
        }
        var compiledJson = compiledList.ToJsonString(ConfigStore.SerializerOptions);

        var activeProfile = configStore.Current.GetActiveProfile();
        var connectionJson = JsonSerializer.Serialize(activeProfile.Connection, ConfigStore.SerializerOptions);
        var scheduleJson = JsonSerializer.Serialize(configStore.Current.Schedule, ConfigStore.SerializerOptions);

        return new CoreBaselineSnapshots(rawBytes, normalizedText, compiledJson, connectionJson, scheduleJson);
    }

    private static void InspectTypeMembersAndNested(Type rootType, string rootLabel, List<string> violations)
    {
        var visitedTypes = new HashSet<Type>();
        var queue = new Queue<(Type Type, string Path)>();
        queue.Enqueue((rootType, rootLabel));

        while (queue.Count > 0)
        {
            var (current, path) = queue.Dequeue();
            if (!visitedTypes.Add(current))
                continue;

            const BindingFlags AllDeclared =
                BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Instance | BindingFlags.Static |
                BindingFlags.DeclaredOnly;

            // Walk inheritance hierarchy up to object
            for (var cursor = current; cursor is not null && cursor != typeof(object); cursor = cursor.BaseType)
            {
                foreach (var ctor in cursor.GetConstructors(AllDeclared))
                {
                    foreach (var p in ctor.GetParameters())
                    {
                        CheckTypeExpression(p.ParameterType, $"{path}..ctor({p.Name})", violations, new HashSet<Type>());
                    }
                }

                foreach (var field in cursor.GetFields(AllDeclared))
                {
                    CheckTypeExpression(field.FieldType, $"{path}.field:{field.Name}", violations, new HashSet<Type>());
                }

                foreach (var prop in cursor.GetProperties(AllDeclared))
                {
                    CheckTypeExpression(prop.PropertyType, $"{path}.prop:{prop.Name}", violations, new HashSet<Type>());
                }

                foreach (var method in cursor.GetMethods(AllDeclared))
                {
                    if (method.IsSpecialName)
                        continue;

                    CheckTypeExpression(method.ReturnType, $"{path}.method:{method.Name}():return", violations, new HashSet<Type>());
                    foreach (var p in method.GetParameters())
                    {
                        CheckTypeExpression(p.ParameterType, $"{path}.method:{method.Name}({p.Name})", violations, new HashSet<Type>());
                    }
                }
            }

            // Also inspect compiler-generated nested closures / async state machines declared inside this type
            foreach (var nested in current.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
            {
                queue.Enqueue((nested, $"{path}+{nested.Name}"));
            }
        }
    }

    private static void InspectExposedInterfacesOfHostContext(Type hostContextType, List<string> violations)
    {
        var inspectedInterfaces = new HashSet<Type>();
        foreach (var prop in hostContextType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            CollectAndInspectInterfaces(prop.PropertyType, $"{hostContextType.Name}.{prop.Name}", inspectedInterfaces, violations);
        }
    }

    private static void CollectAndInspectInterfaces(
        Type type,
        string path,
        HashSet<Type> inspectedInterfaces,
        List<string> violations)
    {
        if (type.IsInterface && type.Namespace is not null && type.Namespace.StartsWith("Haa.", StringComparison.Ordinal))
        {
            if (inspectedInterfaces.Add(type))
            {
                foreach (var p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    CheckTypeExpression(p.PropertyType, $"{path}->{type.Name}.{p.Name}", violations, new HashSet<Type>());
                }

                foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
                {
                    CheckTypeExpression(m.ReturnType, $"{path}->{type.Name}.{m.Name}():return", violations, new HashSet<Type>());
                    foreach (var param in m.GetParameters())
                    {
                        CheckTypeExpression(param.ParameterType, $"{path}->{type.Name}.{m.Name}({param.Name})", violations, new HashSet<Type>());
                    }
                }

                foreach (var ev in type.GetEvents(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (ev.EventHandlerType is not null)
                        CheckTypeExpression(ev.EventHandlerType, $"{path}->{type.Name}.event:{ev.Name}", violations, new HashSet<Type>());
                }
            }
        }

        if (type.IsGenericType)
        {
            foreach (var arg in type.GetGenericArguments())
                CollectAndInspectInterfaces(arg, $"{path}<{arg.Name}>", inspectedInterfaces, violations);
        }

        if (type.HasElementType && type.GetElementType() is { } elem)
        {
            CollectAndInspectInterfaces(elem, $"{path}[]", inspectedInterfaces, violations);
        }
    }

    private static void CheckTypeExpression(Type? type, string location, List<string> violations, HashSet<Type> seen)
    {
        if (type is null || !seen.Add(type))
            return;

        if (ForbiddenCoreTypes.Contains(type))
        {
            violations.Add($"{location} references forbidden core type '{type.FullName}'.");
            return;
        }

        if (type.IsGenericType)
        {
            var genericDef = type.GetGenericTypeDefinition();
            if (ForbiddenCoreTypes.Contains(genericDef))
                violations.Add($"{location} references forbidden generic core type '{genericDef.FullName}'.");

            foreach (var arg in type.GetGenericArguments())
                CheckTypeExpression(arg, $"{location}<{arg.Name}>", violations, seen);
        }

        if (type.HasElementType)
        {
            CheckTypeExpression(type.GetElementType(), $"{location}[]", violations, seen);
        }

        if (typeof(Delegate).IsAssignableFrom(type) && type != typeof(Delegate) && type != typeof(MulticastDelegate))
        {
            var invoke = type.GetMethod("Invoke");
            if (invoke is not null)
            {
                CheckTypeExpression(invoke.ReturnType, $"{location}->delegate:return", violations, seen);
                foreach (var param in invoke.GetParameters())
                    CheckTypeExpression(param.ParameterType, $"{location}->delegate({param.Name})", violations, seen);
            }
        }
    }
}

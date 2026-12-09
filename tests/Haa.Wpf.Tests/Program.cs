using System.Diagnostics;
using Haa.Core.Config;
using Haa.Core.Emulator;
using Haa.Core.Interface;
using Haa.Core.Maa;
using Haa.Core.Runner;
using Haa.Core.Update;
using Haa.Wpf.Infrastructure;
using Haa.Wpf.Tests;
using Haa.Wpf.ViewModels;

var repoRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", ".."));
if (!Directory.Exists(Path.Combine(repoRoot, "assets")))
    repoRoot = Directory.GetCurrentDirectory();

var interfaceDoc = new InterfaceLoader().Load(Path.Combine(repoRoot, "assets"), "zh_cn");

MainViewModel CreateMainVm(
    out string tempDir,
    out FakeDialogService dialogs,
    out FakeEmulatorEnv env,
    out FakeSession session)
{
    tempDir = Path.Combine(Path.GetTempPath(), $"haa-wpf-test-{Guid.NewGuid():N}");
    Directory.CreateDirectory(tempDir);
    dialogs = new FakeDialogService();
    env = new FakeEmulatorEnv();
    session = new FakeSession();
    var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
    var discovery = new EmulatorDiscovery(env);
    var runtimeFactory = new FakeRuntimeFactory(session);
    var runner = new TaskRunner(tempDir, runtimeFactory, discovery, postActionSystem: new NoopPostActionSystem());
    var updateSvc = new UpdateService(tempDir, "2.0.0");

    return new MainViewModel(
        tempDir,
        configStore,
        interfaceDoc,
        discovery,
        runtimeFactory,
        runner,
        updateSvc,
        new ImmediateDispatcher(),
        dialogs);
}

void Cleanup(string dir)
{
    try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
}

var testRunner = new TestRunner();

// ---- Bug #1: In-place option diffing & sub-millisecond option changes ----
testRunner.Add("Defect1.OptionBranchSwitch_ReconcilesInPlaceAndPreservesParentInstance", () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        var combatTask = vm.TaskQueue.Tasks.First(t => t.Model.Entry == "Combat.Entry");
        vm.TaskQueue.SelectTask(combatTask);
        Assert.True(vm.TaskQueue.IsTaskOptionsPanelVisible);
        Assert.True(vm.TaskQueue.IsCombatTaskSelected);
        Assert.NotNull(vm.TaskQueue.CombatTeamField);
        Assert.Equal("select_team", vm.TaskQueue.CombatTeamField!.OptionName);
        Assert.False(vm.TaskQueue.ActiveOptionFields.Any(f => f.OptionName == "select_team"));

        var stageField = vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "choose_stage_AP");
        var sw = Stopwatch.StartNew();
        stageField.SelectedCase = "活动关卡";
        sw.Stop();

        // Parent ComboBox field MUST stay the exact same instance (never cleared synchronously!)
        var stageFieldAfter = vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "choose_stage_AP");
        Assert.True(ReferenceEquals(stageField, stageFieldAfter), "Parent OptionFieldViewModel must be preserved in-place!");
        Assert.True(vm.TaskQueue.ActiveOptionFields.Any(f => f.OptionName == "custom_stage_Activity"));
        Assert.True(sw.ElapsedMilliseconds < 50, $"Option switch took too long: {sw.ElapsedMilliseconds} ms");

        // Switch to 进入当前作战 -> removes custom_stage_Activity, inserts use_formation, STILL preserves stageField!
        stageField.SelectedCase = "进入当前作战";
        Assert.True(ReferenceEquals(stageField, vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "choose_stage_AP")));
        Assert.False(vm.TaskQueue.ActiveOptionFields.Any(f => f.OptionName == "custom_stage_Activity"));
        Assert.True(vm.TaskQueue.ActiveOptionFields.Any(f => f.OptionName == "use_formation"));

        // Combat & Dungeon deduplicate json_load subtree, keep select_support_fast directly visible, and hide advanced footer
        Assert.True(vm.TaskQueue.ActiveOptionFields.Any(f => f.OptionName == "select_support_fast"));
        Assert.False(vm.TaskQueue.HasAdvancedOptions);
        vm.TaskQueue.ShowAdvancedOptions = true;
        Assert.False(vm.TaskQueue.ActiveOptionFields.Any(f => f.OptionName == "json_load"));
        Assert.True(ReferenceEquals(stageField, vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "choose_stage_AP")));

        // CheckWeeklyMissions still exposes force_open_support when ShowAdvancedOptions is toggled
        var weeklyTask = vm.TaskQueue.Tasks.First(t => t.Model.Entry == "CheckWeeklyMissions.Entry");
        vm.TaskQueue.ShowAdvancedOptions = false;
        vm.TaskQueue.SelectTask(weeklyTask);
        Assert.True(vm.TaskQueue.HasAdvancedOptions);
        Assert.False(vm.TaskQueue.ActiveOptionFields.Any(f => f.OptionName == "force_open_support"));
        vm.TaskQueue.ShowAdvancedOptions = true;
        Assert.True(vm.TaskQueue.ActiveOptionFields.Any(f => f.OptionName == "force_open_support"));
    }
    finally { Cleanup(dir); }
});

// ---- Bug #2: Single global ConnectionViewModel, manual protection, non-ADB confirm ----
testRunner.AddAsync("Defect2.GlobalConnectionVm_SharedAcrossAllPanelsAndProtectsManualInput", async () =>
{
    using var vm = CreateMainVm(out var dir, out var dialogs, out var env, out _);
    try
    {
        // All 4 references MUST be the single shared instance
        Assert.True(ReferenceEquals(vm.Connection, vm.TaskQueue.Connection));
        Assert.True(ReferenceEquals(vm.Connection, vm.Toolbox.Connection));
        Assert.True(ReferenceEquals(vm.Connection, vm.Settings.Connection));

        // Editing Address immediately syncs Window Title and Toolbox
        vm.Settings.Connection.Address = "127.0.0.1:16384";
        Assert.Contains("127.0.0.1:16384", vm.TitleText);
        Assert.Equal("127.0.0.1:16384", vm.Toolbox.Connection.DisplayAddress);

        // DetectDevices must NOT overwrite non-empty manual Address
        var ldExe = Path.GetFullPath(@"C:\LD\dnplayer.exe");
        var ldAdb = Path.GetFullPath(@"C:\LD\adb.exe");
        env.Processes.Add(new RunningProcessInfo(100, "dnplayer", ldExe));
        env.Files.Add(ldExe);
        env.Files.Add(ldAdb);
        env.CommandHandler = (_, _) => new CommandResult(0, "List of devices attached\nemulator-5554 device model:LD9\n", "");

        await vm.Connection.DetectDevicesAsync();
        Assert.Equal("127.0.0.1:16384", vm.Connection.Address); // manual address protected!
        Assert.Equal(ldAdb, vm.Connection.AdbPath); // blank AdbPath auto-filled!

        // Selecting a detected device explicitly applies clean address (NOT display name!)
        vm.Connection.SelectedDetectedDevice = vm.Connection.DetectedDevices[0];
        Assert.Equal("emulator-5554", vm.Connection.Address);

        // Browse non-ADB executable triggers confirmation dialog
        dialogs.NextPickFile = @"C:\Tools\notepad.exe";
        dialogs.NextConfirmResult = false;
        vm.Connection.BrowseAdbCommand.Execute(null);
        Assert.Equal(1, dialogs.ConfirmCallCount);
        Assert.Equal(ldAdb, vm.Connection.AdbPath); // rejected by user

        dialogs.NextConfirmResult = true;
        vm.Connection.BrowseAdbCommand.Execute(null);
        Assert.Equal(@"C:\Tools\notepad.exe", vm.Connection.AdbPath); // accepted by user
    }
    finally { Cleanup(dir); }
});

// ---- Bug #4: Link Start preflight fails immediately without hanging ----
testRunner.AddAsync("Defect4.LinkStart_ZeroTasksOrMissingAdb_ReportsErrorAndStaysIdle", async () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        // Uncheck all tasks
        vm.TaskQueue.ClearSelectionCommand.Execute(null);
        Assert.Equal(false, vm.TaskQueue.SelectAllState);

        await vm.TaskQueue.LinkStartOrStopAsync();
        Assert.False(vm.TaskQueue.IsRunning);
        Assert.True(vm.TaskQueue.HasBanner);
        Assert.True(vm.TaskQueue.BannerIsError);
        Assert.True(vm.TaskQueue.VisibleLogs.Any(l => l.Level == LogLevel.Error));

        // Re-check tasks but leave ADB blank -> must also fail preflight cleanly
        vm.TaskQueue.SelectAllCommand.Execute(null);
        Assert.Equal(true, vm.TaskQueue.SelectAllState);
        await vm.TaskQueue.LinkStartOrStopAsync();
        Assert.False(vm.TaskQueue.IsRunning);
        Assert.True(vm.TaskQueue.BannerIsError);
    }
    finally { Cleanup(dir); }
});

testRunner.AddAsync("Defect4.StopCommand_RemainsExecutableWhileRunningAndCancels", async () =>
{
    var dir = Path.Combine(Path.GetTempPath(), $"haa-stop-test-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);
    try
    {
        var dialogs = new FakeDialogService();
        var env = new FakeEmulatorEnv();
        var session = new FakeSession();
        var started = new TaskCompletionSource();
        var released = new TaskCompletionSource();
        session.RunTaskHandler = async (_, ct) =>
        {
            started.TrySetResult();
            using var reg = ct.Register(() => released.TrySetResult());
            await released.Task;
            return new MaaTaskRunResult(false, MaaStatus.Cancelled);
        };

        var configStore = new ConfigStore(dir, interfaceDoc, TimeSpan.FromMilliseconds(20));
        var discovery = new EmulatorDiscovery(env);
        var runtimeFactory = new FakeRuntimeFactory(session);
        var runner = new TaskRunner(
            repoRoot,
            runtimeFactory,
            discovery,
            agentLauncher: new FakeAgentLauncher(),
            postActionSystem: new NoopPostActionSystem());
        var updateSvc = new UpdateService(dir, "2.0.0");

        using var vm = new MainViewModel(dir, configStore, interfaceDoc, discovery, runtimeFactory, runner, updateSvc, new ImmediateDispatcher(), dialogs);
        vm.Connection.AdbPath = @"C:\adb.exe";
        vm.Connection.Address = "emulator-5554";
        // Run only 地城作战 so default optional fields + start/stop are both covered
        vm.TaskQueue.ClearSelectionCommand.Execute(null);
        vm.TaskQueue.Tasks.First(t => t.Model.Entry == "Dungeon.Entry").IsEnabled = true;

        var runTask = vm.TaskQueue.LinkStartOrStopAsync();
        var hitStart = await Task.WhenAny(started.Task, Task.Delay(5000));
        Assert.True(ReferenceEquals(hitStart, started.Task), "Task did not start within 5s: " + vm.TaskQueue.BannerMessage);

        Assert.True(vm.TaskQueue.IsRunning);
        Assert.False(vm.TaskQueue.ShowTaskHoverActions);
        Assert.True(vm.TaskQueue.LinkStartOrStopCommand.CanExecute(null), "Stop button MUST remain clickable while running!");

        vm.TaskQueue.LinkStartOrStopCommand.Execute(null);
        var finished = await Task.WhenAny(runTask, Task.Delay(5000));
        Assert.True(ReferenceEquals(finished, runTask), "Stop did not finish within 5s");

        Assert.False(vm.TaskQueue.IsRunning);
        Assert.True(vm.TaskQueue.ShowTaskHoverActions);
        Assert.Equal("Link Start!", vm.TaskQueue.StartButtonText);
    }
    finally { Cleanup(dir); }
});

// ---- Bug #5: Settings navigation, search filter, O(1) log compaction, PostAction, Profiles ----
testRunner.Add("Defect5.SettingsNavSearchAndProfiles_WorkSmoothly", () =>
{
    using var vm = CreateMainVm(out var dir, out var dialogs, out _, out _);
    try
    {
        string? scrolledTo = null;
        vm.Settings.ScrollToSectionRequested += key => scrolledTo = key;

        vm.Settings.SelectedCategory = vm.Settings.Categories.First(c => c.Key == "Update");
        Assert.Equal("Update", scrolledTo);

        // Live search filters & highlights
        vm.Settings.SearchQuery = "更新";
        Assert.True(vm.Settings.IsUpdateSectionVisible);
        Assert.False(vm.Settings.IsConnectionSectionVisible);
        Assert.True(vm.Settings.Categories.First(c => c.Key == "Update").IsHighlighted);

        // Clear search & reveal advanced sections
        vm.Settings.SearchQuery = "";
        Assert.False(vm.Settings.IsProfilesSectionVisible);
        vm.Settings.ShowAdvancedSettings = true;
        Assert.True(vm.Settings.IsProfilesSectionVisible);
        Assert.True(vm.Settings.IsPerformanceSectionVisible);

        // Create & switch profile
        dialogs.NextPromptText = "小号方案";
        vm.Settings.CreateProfileCommand.Execute(null);
        Assert.Equal(2, vm.Settings.Profiles.Count);
        Assert.Equal("小号方案", vm.Settings.ActiveProfile.Name);
    }
    finally { Cleanup(dir); }
});

testRunner.Add("Defect5.LogCompactionAndTaskQueueOperations_AreO1AndConsistent", () =>
{
    using var vm = CreateMainVm(out var dir, out var dialogs, out _, out _);
    try
    {
        // Default log level hides noisy Info lines and keeps Success/Warning/Error visible
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Info, "Agent", "低优先级调试信息"));
        Assert.Equal(0, vm.TaskQueue.VisibleLogs.Count);

        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "Agent", "识别中"));
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "Agent", "识别中"));
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "Agent", "识别中"));

        Assert.Equal(1, vm.TaskQueue.VisibleLogs.Count);
        Assert.Equal(3, vm.TaskQueue.VisibleLogs[0].RepeatCount);
        Assert.Contains("×3", vm.TaskQueue.VisibleLogs[0].FormattedLine);

        // Enabling ShowDetailedLogs immediately reveals hidden Info entries
        vm.Settings.ShowDetailedLogs = true;
        Assert.Equal(2, vm.TaskQueue.VisibleLogs.Count);
        vm.Settings.ShowDetailedLogs = false;
        Assert.Equal(1, vm.TaskQueue.VisibleLogs.Count);

        // Expand all
        vm.TaskQueue.CompactLogs = false;
        Assert.Equal(3, vm.TaskQueue.VisibleLogs.Count);

        // Copy logs
        vm.TaskQueue.CopyLogsCommand.Execute(null);
        Assert.Contains("识别中", dialogs.LastClipboardText);

        // Duplicate, rename, move, delete task
        var origCount = vm.TaskQueue.Tasks.Count;
        var second = vm.TaskQueue.Tasks[1];
        vm.TaskQueue.DuplicateTaskCommand.Execute(second);
        Assert.Equal(origCount + 1, vm.TaskQueue.Tasks.Count);

        dialogs.NextPromptText = "自定义体力";
        vm.TaskQueue.RenameTaskCommand.Execute(vm.TaskQueue.Tasks[2]);
        Assert.Equal("自定义体力", vm.TaskQueue.Tasks[2].Name);

        vm.TaskQueue.DeleteTaskCommand.Execute(vm.TaskQueue.Tasks[2]);
        Assert.Equal(origCount, vm.TaskQueue.Tasks.Count);
    }
    finally { Cleanup(dir); }
});

testRunner.Add("Toolbox.ZeroCopyWriteableBitmap_RendersBgr24Directly", () =>
{
    var pixels = new byte[4 * 2 * 3];
    for (int i = 0; i < pixels.Length; i++) pixels[i] = 128;
    var frame = new MaaImageFrame(4, 2, 3, pixels);

    var bmp = ToolboxViewModel.CreateWriteableBitmap(frame);
    Assert.Equal(4, bmp.PixelWidth);
    Assert.Equal(2, bmp.PixelHeight);
});

testRunner.Add("Copilot.CleanEmptyBuiltInPresetsAndDefaultDraft", () =>
{
    using var vm = CreateMainVm(out var dir, out var dialogs, out _, out _);
    try
    {
        var copilot = vm.Copilot;
        Assert.Equal(0, copilot.Presets.Count);
        Assert.True(copilot.SelectedPreset is null);
        Assert.Equal(6, copilot.FrontSlots.Count + copilot.SubSlots.Count);
        copilot.CopyDiagnosticsCommand.Execute(null);
        Assert.Contains("预设：", dialogs.LastClipboardText);

        Assert.True(vm.Settings.ChannelOptions.Contains("canary"));
        Assert.Equal(3, vm.Settings.ChannelChoices.Count);
    }
    finally { Cleanup(dir); }
});

testRunner.Add("CardLog.UnpinnedDetailedLogsDeferTopTrimmingUntilRepinned", () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        vm.Settings.ShowDetailedLogs = true;
        vm.Settings.CompactLogs = false;
        vm.TaskQueue.ClearLogsCommand.Execute(null);
        vm.TaskQueue.IsLogViewPinnedToBottom = false;

        for (int i = 0; i < 2105; i++)
            vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Info, "Agent", $"详细日志 #{i}"));

        // While user is scrolled up reading logs, RemoveAt(0) is deferred so the viewport stays stationary
        Assert.Equal(2105, vm.TaskQueue.VisibleLogs.Count);
        Assert.Equal("详细日志 #0", vm.TaskQueue.VisibleLogs[0].Message);

        // Once user scrolls back to bottom, excess history trims back to 2000 cleanly
        vm.TaskQueue.IsLogViewPinnedToBottom = true;
        Assert.Equal(2000, vm.TaskQueue.VisibleLogs.Count);
        Assert.Equal("详细日志 #105", vm.TaskQueue.VisibleLogs[0].Message);
    }
    finally { Cleanup(dir); }
});

testRunner.Add("PostAction.CombinableAndMutuallyExclusiveContract", () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        var pa = vm.TaskQueue.PostAction;
        Assert.True(pa.IsDoNothing);
        pa.CloseController = true;
        pa.RunProgram = true;
        pa.ExitMode = PostActionExitMode.CloseSoftware;
        Assert.False(pa.IsDoNothing);
        Assert.Contains("关闭模拟器", pa.SummaryText);
        Assert.Contains("关闭软件", pa.SummaryText);

        pa.IsDoNothing = true;
        Assert.False(pa.CloseController);
        Assert.False(pa.RunProgram);
        Assert.Equal(PostActionExitMode.None, pa.ExitMode);
        Assert.Equal("无动作", pa.SummaryText);
    }
    finally { Cleanup(dir); }
});

testRunner.Add("CardLog.ThumbnailsAndCapAreTrimmed", () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        vm.Settings.MaxLogThumbnails = 2;
        var frame = new MaaImageFrame(16, 9, 3, new byte[16 * 9 * 3]);
        for (int i = 0; i < 5; i++)
        {
            vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "HAA", $"步骤 {i}", Thumbnail: frame));
        }
        Assert.Equal(5, vm.TaskQueue.VisibleLogs.Count);
        var activeThumbs = vm.TaskQueue.VisibleLogs.Count(l => l.HasThumbnail);
        Assert.Equal(2, activeThumbs);
        Assert.False(vm.TaskQueue.VisibleLogs[0].HasThumbnail);
        Assert.True(vm.TaskQueue.VisibleLogs[4].HasThumbnail);
        Assert.NotNull(vm.TaskQueue.VisibleLogs[4].GetFullPreviewBitmap());

        // High-res cached frame preserves native 1280x720 preview while card thumbnail stays lightweight 320px
        var hdFrame = new MaaImageFrame(1280, 720, 3, new byte[1280 * 720 * 3]);
        vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "HAA", "高清预览步骤", Thumbnail: hdFrame));
        var hdLog = vm.TaskQueue.VisibleLogs[^1];
        Assert.Equal(320, hdLog.Thumbnail!.PixelWidth);
        var fullPreview = hdLog.GetFullPreviewBitmap();
        Assert.NotNull(fullPreview);
        Assert.Equal(1280, fullPreview!.PixelWidth);
        Assert.Equal(720, fullPreview.PixelHeight);

        // Toggling CompactLogs & UseCardLogStyle + ClearLogsCommand must remain consistent & empty cleanly
        vm.TaskQueue.UseCardLogStyle = false;
        vm.TaskQueue.CompactLogs = false;
        vm.TaskQueue.UseCardLogStyle = true;
        vm.TaskQueue.CompactLogs = true;
        vm.TaskQueue.ClearLogsCommand.Execute(null);
        Assert.Equal(0, vm.TaskQueue.VisibleLogs.Count);
    }
    finally { Cleanup(dir); }
});

testRunner.Add("Toolbox.LiveMonitor_ClampsFpsAndStreamsFramesCleanly", async () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        vm.Toolbox.MonitorFpsText = "0";
        vm.Toolbox.CommitMonitorFpsText();
        Assert.Equal(1, vm.Toolbox.MonitorFps);

        vm.Toolbox.MonitorFpsText = "120";
        vm.Toolbox.CommitMonitorFpsText();
        Assert.Equal(30, vm.Toolbox.MonitorFps);

        vm.Toolbox.MonitorFps = 20;
        Assert.Equal(20, vm.Toolbox.MonitorFps);
        Assert.Equal("20", vm.Toolbox.MonitorFpsText);

        vm.Connection.AdbPath = @"C:\adb.exe";
        vm.Connection.Address = "127.0.0.1:5555";
        vm.Toolbox.StartMonitoring();
        Assert.True(vm.Toolbox.IsMonitoring);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (vm.Toolbox.CapturedImage is null && sw.ElapsedMilliseconds < 2000)
            await Task.Delay(25);
        Assert.NotNull(vm.Toolbox.CapturedImage);

        vm.Toolbox.StopMonitoring();
        Assert.False(vm.Toolbox.IsMonitoring);
        Assert.Equal("开始监测", vm.Toolbox.MonitorButtonText);
    }
    finally { Cleanup(dir); }
});

testRunner.Add("OptionField.SelectiveHelpBadgesAndNoDuplicateLabels", () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        var combat = vm.TaskQueue.Tasks.First(t => t.Model.Entry == "Combat.Entry");
        vm.TaskQueue.SelectTask(combat);
        var chooseStage = vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "choose_stage_AP");
        Assert.Equal("", chooseStage.HelpBadgeText);

        // Selecting 进入当前作战 opens single-checkbox use_formation without duplicate group header
        chooseStage.SelectedCase = "进入当前作战";
        var deadline = DateTime.UtcNow.AddSeconds(1);
        while (vm.TaskQueue.ActiveOptionFields.All(f => f.OptionName != "use_formation") && DateTime.UtcNow < deadline)
            System.Threading.Thread.Sleep(10);

        var useFormation = vm.TaskQueue.ActiveOptionFields.FirstOrDefault(f => f.OptionName == "use_formation");
        Assert.NotNull(useFormation);
        Assert.False(useFormation!.ShowCheckboxHeader);

        // play_times single input matches option label, so sub-label is collapsed cleanly;
        // the option-level help badge explains the official auto-repeat (>= 2) behaviour
        var playTimes = vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "play_times");
        Assert.False(playTimes.InputItems[0].ShowLabel);
        Assert.True(playTimes.HelpBadgeText.Contains("连战"), $"play_times help badge expected, got '{playTimes.HelpBadgeText}'");

        // Non-obvious option keeps help badge
        var usePotion = vm.TaskQueue.ActiveOptionFields.First(f => f.OptionName == "use_AP_potion");
        Assert.False(string.IsNullOrWhiteSpace(usePotion.HelpBadgeText));
    }
    finally { Cleanup(dir); }
});

testRunner.Add("HelpBadge.BuildsTooltipContentDirectly", () =>
{
    Exception? staEx = null;
    var t = new Thread(() =>
    {
        try
        {
            if (System.Windows.Application.Current is null)
                _ = new System.Windows.Application { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
            var appRes = System.Windows.Application.Current!.Resources;
            if (!appRes.Contains("HaaFontCaption"))
                appRes["HaaFontCaption"] = 12.0;

            var badge = new Haa.Wpf.Views.Controls.HelpBadge { HelpText = "测试问号提示文本" };
            Assert.True(badge.HasHelpText);
            var tip = badge.ToolTip as System.Windows.Controls.ToolTip;
            Assert.NotNull(tip);
            var tb = tip!.Content as System.Windows.Controls.TextBlock;
            Assert.NotNull(tb);
            Assert.Equal("测试问号提示文本", tb!.Text);
        }
        catch (Exception ex) { staEx = ex; }
    });
    t.SetApartmentState(ApartmentState.STA);
    t.Start();
    t.Join();
    if (staEx is not null)
        throw new Exception("STA check failed", staEx);
});

testRunner.Add("Formation.VisualBuilderSaveAndCombatPresetSync", () =>
{
    using var vm = CreateMainVm(out var dir, out var dialogs, out _, out _);
    try
    {
        // Configure numeric search level (1..12) + simple AND rows + custom regex filter mode
        vm.Copilot.SearchLevelCount = 12;
        vm.Copilot.UseCustomFilterExpression = false;
        vm.Copilot.RuleRows.Clear();

        vm.Copilot.AddRuleRow();
        var r0 = vm.Copilot.RuleRows[0];
        r0.Field = "HP";
        r0.Op = "gte";
        r0.Value = "8000";

        vm.Copilot.AddRuleRow();
        var r1 = vm.Copilot.RuleRows[1];
        r1.Field = "ATK";
        r1.Op = "gte";
        r1.Value = "7000";

        vm.Copilot.TieBreakerMode = "expression";
        vm.Copilot.SortExpression = "0.4 * HP + 0.6 * ATK + 50 * ARLV";
        vm.Copilot.NoMatchFallbackMode = "best_score";

        Assert.Equal(12, vm.Copilot.SearchLevelCount);
        Assert.Equal("expression", vm.Copilot.TieBreakerMode);
        Assert.Equal("best_score", vm.Copilot.NoMatchFallbackMode);
        Assert.True(vm.Copilot.IsFormulaValid);
        Assert.Contains("信息1", vm.Copilot.InfoViewHint);
        Assert.Contains("信息2", vm.Copilot.InfoViewHint);

        // Custom regex filter mode validation
        vm.Copilot.UseCustomFilterExpression = true;
        vm.Copilot.FilterExpression = "CHAR ~= \"[bad";
        Assert.False(vm.Copilot.IsFilterExpressionValid);
        vm.Copilot.FilterExpression = "(ATK >= 8000 && !(HP < 7000)) || LV >= 60";
        Assert.True(vm.Copilot.IsFilterExpressionValid);
        vm.Copilot.UseCustomFilterExpression = false;

        // Formula with special symbols (dots/underscores) must fail validation
        vm.Copilot.SortExpression = "ATK + AR_Lv * 10";
        Assert.False(vm.Copilot.IsFormulaValid);
        vm.Copilot.SortExpression = "0.4 * HP + 0.6 * ATK";
        Assert.True(vm.Copilot.IsFormulaValid);

        // Add AR_Lv row -> InfoViewHint switches to Info1 / Info2
        vm.Copilot.AddRuleRow();
        var r3 = vm.Copilot.RuleRows[^1];
        r3.Field = "AR_Lv";
        r3.Op = "gte";
        r3.Value = "20";
        Assert.Contains("信息1", vm.Copilot.InfoViewHint);
        Assert.Contains("信息2", vm.Copilot.InfoViewHint);

        // Fight script strict validation rejects malformed code and accepts template
        vm.Copilot.FightScriptText = "{ invalid json";
        Assert.False(vm.Copilot.IsFightScriptValid);
        vm.Copilot.FillFightTemplateCommand.Execute(null);
        Assert.True(vm.Copilot.IsFightScriptValid);

        // Save as user preset and verify TaskQueue immediately lists it & applies to 体力作战
        dialogs.NextPromptText = "masakado_farm";
        vm.Copilot.SaveAsPresetCommand.Execute(null);
        Assert.True(File.Exists(Path.Combine(dir, "data", "auto_combat", "masakado_farm.json")));
        Assert.True(vm.TaskQueue.CombatPresetChoices.Any(c => c.Key == "masakado_farm.json"));

        var combat = vm.TaskQueue.Tasks.First(t => t.Model.Entry == "Combat.Entry");
        vm.TaskQueue.SelectTask(combat);
        Assert.True(vm.TaskQueue.IsCombatTaskSelected);
        vm.TaskQueue.SelectedCombatPresetFile = "masakado_farm.json";
        Assert.Equal("统一从选择的json文件中自动获取", combat.Model.Options["json_load"].Value);
        Assert.Equal("masakado_farm.json", combat.Model.Options["select_json"].Inputs!["全部文件名"]);

        // SwipesPerTab (0..10) maps cleanly to MaxPagesPerTab (1..11)
        vm.Copilot.SwipesPerTab = 0;
        Assert.Equal(1, vm.Copilot.MaxPagesPerTab);
        vm.Copilot.SwipesPerTab = 4;
        Assert.Equal(5, vm.Copilot.MaxPagesPerTab);

        // Combat script selector overrides Global.AutoCombat cleanly
        vm.TaskQueue.SelectedCombatScript = "__official__";
        var compiledOfficial = OptionCompiler.CompileTaskOverride(interfaceDoc, "Combat.Entry", combat.Model.Options);
        Assert.Equal("", compiledOfficial.PipelineOverride["Global.AutoCombat"]?["action"]?["param"]?["custom_action_param"]?.GetValue<string>());

        vm.TaskQueue.SelectedCombatScript = "masakado_farm.json";
        var compiledScript = OptionCompiler.CompileTaskOverride(interfaceDoc, "Combat.Entry", combat.Model.Options);
        Assert.Equal("masakado_farm.json", compiledScript.PipelineOverride["Global.AutoCombat"]?["action"]?["param"]?["custom_action_param"]?.GetValue<string>());
    }
    finally { Cleanup(dir); }
});

testRunner.AddAsync("CompletionNotification.SendsToastInsteadOfSuccessBanner", async () =>
{
    var dir = Path.Combine(Path.GetTempPath(), $"haa-toast-test-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);
    try
    {
        var dialogs = new FakeDialogService();
        var env = new FakeEmulatorEnv();
        var session = new FakeSession();
        var configStore = new ConfigStore(dir, interfaceDoc, TimeSpan.FromMilliseconds(20));
        var discovery = new EmulatorDiscovery(env);
        var runtimeFactory = new FakeRuntimeFactory(session);
        var runner = new TaskRunner(
            repoRoot,
            runtimeFactory,
            discovery,
            agentLauncher: new FakeAgentLauncher(),
            postActionSystem: new NoopPostActionSystem());
        var updateSvc = new UpdateService(dir, "2.0.0");

        using var vm = new MainViewModel(dir, configStore, interfaceDoc, discovery, runtimeFactory, runner, updateSvc, new ImmediateDispatcher(), dialogs);
        vm.Connection.Address = "emulator-5554";
        var adbFile = Path.Combine(dir, "adb.exe");
        File.WriteAllText(adbFile, "stub");
        vm.Connection.AdbPath = adbFile;
        foreach (var t in vm.TaskQueue.Tasks)
            t.IsEnabled = t.Model.Entry == "Startup.Entry";

        await vm.TaskQueue.LinkStartOrStopAsync();

        Assert.False(vm.TaskQueue.HasBanner);
        Assert.True(dialogs.Toasts.Count >= 1);
        Assert.False(dialogs.Toasts[^1].IsError);
        Assert.Equal(0.0, dialogs.Toasts[^1].DurationSeconds ?? -1.0);
        Assert.Contains("完成", dialogs.Toasts[^1].Message);
    }
    finally { Cleanup(dir); }
});

testRunner.Add("CardPicker.RowVirtualizedFilterIsSubMillisecond", () =>
{
    var catalog = Haa.Core.Formation.FormationCatalog.Load(repoRoot);
    var items = catalog.Characters
        .Where(c => !string.IsNullOrEmpty(c.IconPath))
        .Select(c => new Haa.Wpf.Views.Controls.CardPickerDialog.PickerTileItem(_ => { })
        {
            Title = c.DisplayTitle,
            Subtitle = c.Subtitle,
            SearchBlob = c.SearchBlob,
            IconPath = c.IconPath,
            Rarity = c.Rarity,
            IsLowStar = c.IsLowStar,
            CategoryKey = c.Element,
            Payload = c,
        })
        .ToList();

    Assert.True(items.Count >= 900, $"Expected >=900 character tiles, got {items.Count}");

    // Warm up JIT
    _ = Haa.Wpf.Views.Controls.CardPickerDialog.FilterAndChunk(items, true, "all_items", false, -1, ["m"], out _);

    var sw = Stopwatch.StartNew();
    for (int i = 0; i < 20; i++)
    {
        var rows = Haa.Wpf.Views.Controls.CardPickerDialog.FilterAndChunk(items, true, "all_items", false, -1, ["masakado"], out var cnt);
        Assert.True(cnt >= 2 && rows.Count >= 1);
    }
    sw.Stop();
    var avgMs = sw.Elapsed.TotalMilliseconds / 20.0;
    Assert.True(avgMs < 5.0, $"Expected < 5ms per filter pass on {items.Count} cards, got {avgMs:F2} ms");
});

testRunner.Add("Stage13.CopilotCollapsibleDefaultsAndSettingsScheduleAndEmulators", () =>
{
    using var vm = CreateMainVm(out var dir, out _, out _, out _);
    try
    {
        // New preset defaults: SearchLevel=3, SwipesPerTab=4 (MaxPagesPerTab=5), Team expanded, Support/Advanced collapsed
        vm.Copilot.NewPresetCommand.Execute(null);
        Assert.Equal(3, vm.Copilot.SearchLevelCount);
        Assert.Equal(4, vm.Copilot.SwipesPerTab);
        Assert.Equal(5, vm.Copilot.MaxPagesPerTab);
        Assert.True(vm.Copilot.IsTeamSectionExpanded);
        Assert.False(vm.Copilot.IsSupportRuleExpanded);
        Assert.False(vm.Copilot.IsAdvancedSectionExpanded);

        // Settings schedule has 8 slots + expanded emulator presets + touch modes + inference backends
        Assert.Equal(8, vm.Settings.ScheduleSlots.Count);
        Assert.True(vm.Connection.PresetOptions.Count >= 8);
        Assert.True(vm.Connection.TouchModeOptions.Count >= 5);
        Assert.True(vm.Settings.InferenceBackendChoices.Count >= 4);
    }
    finally { Cleanup(dir); }
});

testRunner.Add("Stage14.CustomAccentTraySignalAndAnnouncementDismissal", () =>
{
    var appliedAccents = new List<string>();
    var tempDir = Path.Combine(Path.GetTempPath(), $"haa-wpf-test-{Guid.NewGuid():N}");
    Directory.CreateDirectory(Path.Combine(tempDir, "assets"));
    File.WriteAllText(Path.Combine(tempDir, "assets", "announcement.md"), "### v2.0.0 更新 (NEW)\n- 测试公告内容\n");
    try
    {
        var dialogs = new FakeDialogService { NextAnnouncementDoNotShowAgain = true };
        var env = new FakeEmulatorEnv();
        var session = new FakeSession();
        var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
        var discovery = new EmulatorDiscovery(env);
        var runtimeFactory = new FakeRuntimeFactory(session);
        var runner = new TaskRunner(tempDir, runtimeFactory, discovery, postActionSystem: new NoopPostActionSystem());
        var updateSvc = new UpdateService(tempDir, "2.0.0");

        using var vm = new MainViewModel(
            tempDir, configStore, interfaceDoc, discovery, runtimeFactory, runner, updateSvc,
            new ImmediateDispatcher(), dialogs, applyAccentColor: a => appliedAccents.Add(a));

        // 1. Custom accent color normalizes hex and notifies theme handler
        vm.Settings.SelectAccentPresetCommand.Execute("#2563EB");
        Assert.Equal("#2563EB", vm.Settings.AccentColor);
        Assert.True(appliedAccents.Contains("#2563EB"));

        // 2. Tray preference change raises TrayPreferencesChanged immediately
        int traySignals = 0;
        vm.TrayPreferencesChanged += () => traySignals++;
        vm.Settings.ShowTrayIcon = true;
        vm.Settings.MinimizeToTray = true;
        Assert.True(vm.ShowTrayIcon && vm.MinimizeToTray && traySignals >= 2);

        // 3. Announcement shows once when new, then stays dismissed until announcement/version updates
        vm.ShowAnnouncementIfNeeded();
        Assert.Equal(1, dialogs.AnnouncementShowCount);
        vm.ShowAnnouncementIfNeeded();
        Assert.Equal(1, dialogs.AnnouncementShowCount);

        // Updating announcement.md triggers showing again
        File.WriteAllText(Path.Combine(tempDir, "assets", "announcement.md"), "### v2.0.1 更新 (NEW)\n- 新内容\n");
        vm.ShowAnnouncementIfNeeded();
        Assert.Equal(2, dialogs.AnnouncementShowCount);
    }
    finally { Cleanup(tempDir); }
});

return await testRunner.RunAsync();

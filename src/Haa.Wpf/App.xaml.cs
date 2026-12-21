using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Haa.Core;
using Haa.Core.Config;
using Haa.Core.Emulator;
using Haa.Core.Formation;
using Haa.Core.Interface;
using Haa.Core.Maa;
using Haa.Core.Runner;
using Haa.Core.Update;
using Haa.Wpf.Infrastructure;
using Haa.Wpf.ViewModels;

namespace Haa.Wpf;

public partial class App : Application
{
    private SingleInstanceGuard? _singleInstanceGuard;
    private MainViewModel? _mainViewModel;
    private AppLaunchOptions _launchOptions = AppLaunchOptions.Default;
    private string _currentTheme = "Light";
    private string _currentAccentColor = "#F0A020";
    private bool _smokeUiMode;
    private string? _captureUiDir;
    private int _unhandledExceptionCount;

    protected override void OnStartup(StartupEventArgs e)
    {
        var swStartup = Stopwatch.StartNew();
        base.OnStartup(e);

        _launchOptions = AppLaunchOptions.Parse(e.Args);
        _smokeUiMode = _launchOptions.SmokeUi;
        _captureUiDir = _launchOptions.CaptureUiDir;
        AppDomain.CurrentDomain.UnhandledException += (_, ue) =>
        {
            var rp = Environment.GetEnvironmentVariable("HAA_SMOKE_REPORT");
            if (!string.IsNullOrWhiteSpace(rp))
                File.WriteAllText(rp, $"STATUS=UNHANDLED_EXCEPTION\nERROR={ue.ExceptionObject}\n");
        };
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        // 1. Single-instance guard (skip in smoke-ui mode if another instance exists)
        if (!_smokeUiMode)
        {
            _singleInstanceGuard = SingleInstanceGuard.TryAcquire();
            if (!_singleInstanceGuard.IsPrimaryInstance)
            {
                if (_launchOptions.AutoRun)
                {
                    var payload = new ScheduleTriggerPayload(
                        AutoRun: true,
                        ScheduleSlotIndex: _launchOptions.ScheduleSlotIndex,
                        TriggeredAtLocal: DateTime.Now);
                    _singleInstanceGuard.TrySignalPrimaryInstance(payload);
                }
                else
                {
                    if (!_singleInstanceGuard.TrySignalPrimaryInstance())
                        MessageBox.Show("HAA 已在运行中，请勿重复启动。", "HAA", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                _singleInstanceGuard.Dispose();
                _singleInstanceGuard = null;
                Shutdown(0);
                return;
            }
        }

        // 2. Locate appRoot (supports both packaged layout and dev bin/Release output!)
        var appRoot = ResolveAppRoot();

        // Register native MaaFramework search dirs (packaged appRoot or dev .venv)
        MaaNative.RegisterNativeSearchPaths(
            appRoot,
            AppContext.BaseDirectory,
            Path.Combine(appRoot, ".venv", "Lib", "site-packages", "maa", "bin"));

        // 3. Early pending update recovery BEFORE InterfaceLoader.Load() (never in smoke-ui mode).
        //    Corrupted or missing assets/interface.json MUST NOT block pending update handoff.
        var updateService = new UpdateService(appRoot, HaaCoreInfo.ArchitectureVersion);
        if (ExecutePendingUpdateOrLoadInterface(appRoot, _smokeUiMode, updateService, out var loadedInterfaceDoc))
        {
            Shutdown(0);
            return;
        }

        // 4. Fast local load (< 10ms total): initialize ConfigStore with loaded interface.json
        var interfaceDoc = loadedInterfaceDoc!;
        var configStore = new ConfigStore(appRoot, interfaceDoc);
        var tLoadMs = swStartup.ElapsedMilliseconds;

        // 5. Apply saved theme, custom accent color & transition speed instantly
        TransitionHelper.SetSpeed(configStore.Current.Ui.TransitionSpeed);
        ApplyTheme(configStore.Current.Ui.Theme, configStore.Current.Ui.AccentColor);

        // 6. Wire zero-singleton DI graph
        var dispatcher = new WpfDispatcher(Dispatcher);
        var dialogs = new WpfDialogService();
        var discovery = new EmulatorDiscovery();
        var runtimeFactory = new NativeMaaRuntimeFactory(
            appRoot,
            AppContext.BaseDirectory,
            Path.Combine(appRoot, ".venv", "Lib", "site-packages", "maa", "bin"));
        var taskRunner = new TaskRunner(appRoot, runtimeFactory, discovery);
        var toolStateStore = new JsonToolStateStore(Path.Combine(appRoot, "config", "tools"));
        var retentionPolicy = DebugRetentionPolicyService.FromAppRoot(configStore, appRoot);
        var characterCatalog = new CharacterCatalogService(appRoot);
        var connectOptionsBuilder = new MaaConnectOptionsBuilder(discovery);

        _mainViewModel = new MainViewModel(
            appRoot,
            configStore,
            interfaceDoc,
            discovery,
            runtimeFactory,
            taskRunner,
            updateService,
            dispatcher,
            dialogs,
            theme => ApplyTheme(theme, _currentAccentColor),
            accent => ApplyTheme(_currentTheme, accent),
            launchOptions: _launchOptions,
            toolStateStore: toolStateStore,
            retentionPolicy: retentionPolicy,
            characterCatalog: characterCatalog,
            connectOptionsBuilder: connectOptionsBuilder);
        var tVmMs = swStartup.ElapsedMilliseconds;

        var window = new MainWindow(_mainViewModel);
        var tWinMs = swStartup.ElapsedMilliseconds;
        MainWindow = window;

        _singleInstanceGuard?.StartActivationListener(
            onActivationRequested: () => Dispatcher.BeginInvoke(() => _mainViewModel?.RequestBringToFront()),
            onScheduleTriggerReceived: payload => Dispatcher.BeginInvoke(() => _mainViewModel?.HandleForwardedScheduleTrigger(payload)));

        window.ContentRendered += async (_, _) =>
        {
            swStartup.Stop();
            var ms = swStartup.ElapsedMilliseconds;
            Trace.WriteLine($"[HAA] Cold start to interactive: {ms} ms (load={tLoadMs} vm={tVmMs} win={tWinMs})");

            if (_smokeUiMode)
            {
                await RunSmokeUiVerificationAsync(window, ms, tLoadMs, tVmMs, tWinMs);
                return;
            }

            if (!_launchOptions.AutoRun)
                _mainViewModel.ShowAnnouncementIfNeeded();
            _ = _mainViewModel.RunPostStartupTasksAsync();
        };

        if (!_smokeUiMode && configStore.Current.Ui.StartMinimized)
            window.WindowState = WindowState.Minimized;

        window.Show();
    }

    private static void SaveWindowScreenshot(Window window, string? dir, string fileName)
    {
        if (string.IsNullOrWhiteSpace(dir)) return;
        Directory.CreateDirectory(dir);
        window.UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(window);
        var width = Math.Max(1, (int)Math.Round(window.ActualWidth * dpi.DpiScaleX));
        var height = Math.Max(1, (int)Math.Round(window.ActualHeight * dpi.DpiScaleY));
        var rtb = new RenderTargetBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        rtb.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(Path.Combine(dir, fileName));
        encoder.Save(fs);
    }

    private async Task RunSmokeUiVerificationAsync(MainWindow window, long startupMs, long tLoadMs, long tVmMs, long tWinMs)
    {
        var savedTransitionSpeed = TransitionHelper.CurrentSpeed;
        try
        {
            var vm = _mainViewModel!;
            // Disable animated opacity transitions during synchronous screenshot capture so every frame renders at full Opacity=1.
            TransitionHelper.SetSpeed("None");

            // Seed sample step-thumbnail card logs in capture mode (purely in-memory for visual check)
            if (!string.IsNullOrWhiteSpace(_captureUiDir) && vm.TaskQueue.VisibleLogs.Count == 0)
            {
                var sampleW = 160;
                var sampleH = 90;
                var samplePixels = new byte[sampleW * sampleH * 3];
                for (int y = 0; y < sampleH; y++)
                {
                    for (int x = 0; x < sampleW; x++)
                    {
                        var i = (y * sampleW + x) * 3;
                        samplePixels[i] = (byte)(30 + (x * 160 / sampleW));
                        samplePixels[i + 1] = (byte)(60 + (y * 120 / sampleH));
                        samplePixels[i + 2] = 45;
                    }
                }
                var sampleThumb = new MaaImageFrame(sampleW, sampleH, 3, samplePixels);
                vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Info, "HAA", "开始任务：启动游戏", IsSectionDivider: true));
                vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Info, "HAA", "步骤：主界面确认", Thumbnail: sampleThumb));
                vm.TaskQueue.AppendLogOnUiThread(new HaaLogEntry(DateTime.Now, LogLevel.Success, "HAA", "完成任务：启动游戏", DurationText: "用时 0h 0m 4s", Thumbnail: sampleThumb));
                if (vm.TaskQueue.Tasks.Count > 1)
                {
                    vm.TaskQueue.Tasks[0].RunState = TaskRunState.Succeeded;
                    vm.TaskQueue.Tasks[1].RunState = TaskRunState.Running;
                }
            }

            // Capture Tab 1: Startup panel (with card logs + task state tints)
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
            SaveWindowScreenshot(window, _captureUiDir, "01_task_queue_startup.png");

            // Select Dungeon task (地城作战), exercise schema options + capture
            var dungeonTask = vm.TaskQueue.Tasks.FirstOrDefault(t => t.Model.Entry == "Dungeon.Entry");
            if (dungeonTask is not null)
            {
                vm.TaskQueue.SelectTask(dungeonTask);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
                SaveWindowScreenshot(window, _captureUiDir, "02_task_queue_dungeon.png");
            }

            // Select Combat task, toggle advanced options & nested 进入当前作战 -> capture both!
            var combatTask = vm.TaskQueue.Tasks.FirstOrDefault(t => t.Model.Entry == "Combat.Entry");
            if (combatTask is not null)
            {
                vm.TaskQueue.SelectTask(combatTask);
                vm.TaskQueue.ShowAdvancedOptions = true;
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
                SaveWindowScreenshot(window, _captureUiDir, "03_task_queue_combat.png");

                // Normal-settings capture: keep「挑战次数」question-mark help badge visible for visual review
                vm.TaskQueue.ShowAdvancedOptions = false;
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
                SaveWindowScreenshot(window, _captureUiDir, "03a_task_queue_combat_normal.png");
                vm.TaskQueue.ShowAdvancedOptions = true;
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);

                var stageOpt = vm.TaskQueue.ActiveOptionFields.FirstOrDefault(f => f.OptionName == "choose_stage_AP");
                if (stageOpt is not null)
                {
                    var origStage = stageOpt.SelectedCase;
                    stageOpt.SelectedCase = "进入当前作战";
                    await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
                    await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
                    SaveWindowScreenshot(window, _captureUiDir, "03b_combat_current_stage.png");
                    stageOpt.SelectedCase = origStage;
                    await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
                }
            }

            // Exercise every task and select/switch option branch
            foreach (var task in vm.TaskQueue.Tasks.ToList())
            {
                vm.TaskQueue.SelectTask(task);
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);

                foreach (var field in vm.TaskQueue.ActiveOptionFields.ToList())
                {
                    if (field.IsSelect && field.Cases.Count > 1)
                    {
                        var orig = field.SelectedCase;
                        field.SelectedCase = field.Cases[^1].Name;
                        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Normal);
                        field.SelectedCase = orig;
                        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Normal);
                    }
                    else if (field.IsSwitch)
                    {
                        field.SwitchChecked = !field.SwitchChecked;
                        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Normal);
                        field.SwitchChecked = !field.SwitchChecked;
                        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Normal);
                    }
                }
            }

            // Capture PostAction panel
            vm.TaskQueue.SelectPostAction();
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
            SaveWindowScreenshot(window, _captureUiDir, "04_task_queue_postaction.png");

            // Regression check: toggling Compact/Card logs & clearing logs MUST keep full layout width and 0 crashes.
            var origCard = vm.TaskQueue.UseCardLogStyle;
            var origCompact = vm.TaskQueue.CompactLogs;
            var contentBeforeClear = ((FrameworkElement)window.MainTabControl.SelectedContent).ActualWidth;
            vm.TaskQueue.CompactLogs = false;
            vm.TaskQueue.UseCardLogStyle = false;
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
            vm.TaskQueue.UseCardLogStyle = true;
            vm.TaskQueue.CompactLogs = true;
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
            vm.TaskQueue.ClearLogsCommand.Execute(null);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
            var contentAfterClear = ((FrameworkElement)window.MainTabControl.SelectedContent).ActualWidth;
            var contentHeightAfterClear = ((FrameworkElement)window.MainTabControl.SelectedContent).ActualHeight;
            if (contentBeforeClear < 940 || Math.Abs(contentBeforeClear - contentAfterClear) > 1.0 || contentHeightAfterClear < 560)
                throw new InvalidOperationException($"TaskQueueView layout mismatch after ClearLogs: before={contentBeforeClear}, after={contentAfterClear}x{contentHeightAfterClear}");
            SaveWindowScreenshot(window, _captureUiDir, "10_task_queue_after_clear.png");
            vm.TaskQueue.UseCardLogStyle = origCard;
            vm.TaskQueue.CompactLogs = origCompact;

            // Capture Tab 2: Copilot (default + slender top-right Toast + expanded Advanced segmented tab)
            vm.SelectedTabIndex = 1;
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
            window.ShowInAppToast("HAA", "已保存配队：新配队.json", isError: false);
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
            SaveWindowScreenshot(window, _captureUiDir, "05_copilot.png");

            if (!string.IsNullOrWhiteSpace(_captureUiDir))
            {
                vm.Copilot.IsTeamSectionExpanded = false;
                vm.Copilot.IsSupportRuleExpanded = false;
                vm.Copilot.IsAdvancedSectionExpanded = true;
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
                SaveWindowScreenshot(window, _captureUiDir, "05b_copilot_advanced.png");
                vm.Copilot.IsAdvancedSectionExpanded = false;
                vm.Copilot.IsTeamSectionExpanded = true;
            }

            // Capture Tab 3: Toolbox
            vm.SelectedTabIndex = 2;
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
            SaveWindowScreenshot(window, _captureUiDir, "06_toolbox.png");

            // Capture Tab 4: Settings (Light + scrolled UI/Update + Dark + Advanced)
            var origShowAdv = vm.Settings.ShowAdvancedSettings;
            var origTheme = vm.Settings.Theme;
            vm.SelectedTabIndex = 3;
            vm.Settings.ShowAdvancedSettings = true;
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
            SaveWindowScreenshot(window, _captureUiDir, "07_settings_light.png");

            vm.Settings.SelectedCategory = vm.Settings.Categories.FirstOrDefault(c => c.Key == "UiAndLog");
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
            SaveWindowScreenshot(window, _captureUiDir, "09_settings_ui_update.png");

            // Capture custom accent color preview (Sky Blue) and restore original accent
            var origAccent = vm.Settings.AccentColor;
            vm.Settings.AccentColor = "#2563EB";
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
            SaveWindowScreenshot(window, _captureUiDir, "09b_settings_custom_accent.png");
            vm.Settings.AccentColor = origAccent;

            vm.Settings.SelectedCategory = vm.Settings.Categories.FirstOrDefault(c => c.Key == "Connection");
            vm.Settings.Theme = "Dark";
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
            SaveWindowScreenshot(window, _captureUiDir, "08_settings_dark.png");
            vm.Settings.Theme = origTheme;
            vm.Settings.ShowAdvancedSettings = origShowAdv;

            // Capture AnnouncementWindow non-blockingly for visual verification
            if (!string.IsNullOrWhiteSpace(_captureUiDir))
            {
                var annDoc = AnnouncementLoader.Load(ResolveAppRoot(), HaaCoreInfo.ArchitectureVersion);
                if (annDoc is not null)
                {
                    var annWin = new Views.AnnouncementWindow(annDoc, requireScrollToBottom: true, initialChecked: false)
                    {
                        Owner = window
                    };
                    annWin.Show();
                    await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
                    SaveWindowScreenshot(annWin, _captureUiDir, "11_announcement.png");
                    annWin.Close();
                }
            }

            TransitionHelper.SetSpeed(savedTransitionSpeed);

            var reportPath = Environment.GetEnvironmentVariable("HAA_SMOKE_REPORT");
            var report = $"STARTUP_MS={startupMs}\nT_LOAD_MS={tLoadMs}\nT_VM_MS={tVmMs}\nT_WIN_MS={tWinMs}\nUNHANDLED_EXCEPTIONS={_unhandledExceptionCount}\nSTATUS=OK\n";
            if (!string.IsNullOrWhiteSpace(reportPath))
                File.WriteAllText(reportPath, report);

            Console.Write(report);
            Shutdown(_unhandledExceptionCount == 0 ? 0 : 2);
        }
        catch (Exception ex)
        {
            var reportPath = Environment.GetEnvironmentVariable("HAA_SMOKE_REPORT");
            if (!string.IsNullOrWhiteSpace(reportPath))
                File.WriteAllText(reportPath, $"STATUS=FAIL\nERROR={ex}\n");
            Console.Error.WriteLine(ex);
            Shutdown(3);
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Interlocked.Increment(ref _unhandledExceptionCount);
        if (_smokeUiMode)
        {
            // NEVER swallow exceptions in smoke/test mode!
            e.Handled = false;
            return;
        }

        MessageBox.Show($"发生未处理异常：{e.Exception.Message}\n\n{e.Exception.StackTrace}", "HAA 异常", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    public void ApplyTheme(string theme, string? accentHex = null)
    {
        _currentTheme = string.IsNullOrWhiteSpace(theme) ? "Light" : theme;
        if (!string.IsNullOrWhiteSpace(accentHex))
            _currentAccentColor = NormalizeHexColor(accentHex);

        var resolvedTheme = ResolveThemeMode(_currentTheme);
        var isDark = string.Equals(resolvedTheme, "Dark", StringComparison.OrdinalIgnoreCase);

        var accent = ParseColorOrDefault(_currentAccentColor, "#F0A020");
        var accentHover = MixColor(accent, Colors.Black, 0.14);
        var accentSoft = isDark
            ? MixColor(accent, Color.FromRgb(0x1E, 0x20, 0x25), 0.78)
            : MixColor(accent, Colors.White, 0.88);

        Resources["HaaAccentColor"] = accent;
        Resources["HaaAccentHoverColor"] = accentHover;
        Resources["HaaAccentSoftColor"] = accentSoft;
        SetBrush("HaaAccentBrush", accent);
        SetBrush("HaaAccentHoverBrush", accentHover);
        SetBrush("HaaAccentSoftBrush", accentSoft);
        SetBrush("PrimaryBrush", accent);
        SetBrush("DarkPrimaryBrush", accentHover);

        // Update HandyControl + HAA dynamic brushes cleanly (MAA unified pure-white Light / flat Dark surface).
        SetBrush("RegionBrush", isDark ? "#1E2025" : "#FFFFFF");
        SetBrush("SecondaryRegionBrush", isDark ? "#272A32" : "#F5F6F8");
        SetBrush("ThirdlyRegionBrush", isDark ? "#2F333E" : "#ECEEF2");
        SetBrush("BackgroundBrush", isDark ? "#1E2025" : "#FFFFFF");
        SetBrush("BorderBrush", isDark ? "#383D49" : "#E5E7EB");
        SetBrush("SecondaryBorderBrush", isDark ? "#4C5364" : "#CBD2DC");
        SetBrush("PrimaryTextBrush", isDark ? "#F0F2F5" : "#1F2329");
        SetBrush("SecondaryTextBrush", isDark ? "#A6ADB8" : "#646A73");
        SetBrush("ThirdlyTextBrush", isDark ? "#7D8592" : "#8F959E");
        SetBrush("DarkDefaultBrush", isDark ? "#2D3039" : "#E0E0E0");
        SetBrush("MouseOverRegionBrush", isDark ? "#313540" : "#ECEEF2");

        SetBrush("HaaSurfaceBrush", isDark ? "#1E2025" : "#FFFFFF");
        SetBrush("HaaSubtleSurfaceBrush", isDark ? "#272A32" : "#F5F6F8");
        SetBrush("HaaHoverSurfaceBrush", isDark ? "#313540" : "#ECEEF2");
        SetBrush("HaaCardOverlayBrush", isDark ? "#F21E2025" : "#FAFFFFFF");
        SetBrush("HaaShellOverlayBrush", isDark ? "#F21E2025" : "#FAFFFFFF");
        SetBrush("HaaBorderBrush", isDark ? "#383D49" : "#E5E7EB");
        SetBrush("HaaBannerSuccessBgBrush", isDark ? "#183024" : "#EFFAF3");
        SetBrush("HaaBannerSuccessBorderBrush", isDark ? "#2D6B48" : "#A8DFBC");
        SetBrush("HaaBannerErrorBgBrush", isDark ? "#331B1D" : "#FEF1F1");
        SetBrush("HaaBannerErrorBorderBrush", isDark ? "#873432" : "#F3B8B5");
        SetBrush("HaaWarningBannerBgBrush", isDark ? "#322512" : "#FFF7E8");
        SetBrush("HaaWarningBannerBorderBrush", isDark ? "#7D5417" : "#F5C469");
        SetBrush("HaaWarningBannerTextBrush", isDark ? "#F8C872" : "#8A4B08");
        SetBrush("HaaTextPrimaryBrush", isDark ? "#F0F2F5" : "#1F2329");
        SetBrush("HaaTextSecondaryBrush", isDark ? "#A6ADB8" : "#646A73");
        SetBrush("HaaHelpBadgeBrush", isDark ? "#353842" : "#EAECEF");
        SetBrush("HaaTaskRunningBrush", isDark ? "#26326CF3" : "#206C9CF3");
        SetBrush("HaaTaskSucceededBrush", isDark ? "#2490EE90" : "#2060D060");
        SetBrush("HaaTaskFailedBrush", isDark ? "#28FF4444" : "#20FF6666");
        SetBrush("HaaLogInfoBrush", isDark ? "#E6E6E6" : "#1F2329");
        SetBrush("HaaLogDebugBrush", isDark ? "#8B93A1" : "#787D85");
        SetBrush("HaaLogSuccessBrush", isDark ? "#7ED99C" : "#1E8E3E");
        SetBrush("HaaLogWarningBrush", isDark ? "#FFB74D" : "#B26A00");
        SetBrush("HaaLogErrorBrush", isDark ? "#FF6B6B" : "#D93025");
    }

    private void SetBrush(string key, string hex) => SetBrush(key, (Color)ColorConverter.ConvertFromString(hex));

    private void SetBrush(string key, Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        Resources[key] = brush;
    }

    public static string NormalizeHexColor(string? input, string fallback = "#F0A020")
    {
        var raw = (input ?? "").Trim();
        if (raw.Length == 6 && raw.All(Uri.IsHexDigit))
            raw = "#" + raw;
        if (raw.Length == 7 && raw[0] == '#' && raw[1..].All(Uri.IsHexDigit))
            return raw.ToUpperInvariant();
        return fallback;
    }

    private static Color ParseColorOrDefault(string? hex, string fallback)
    {
        try
        {
            return (Color)ColorConverter.ConvertFromString(NormalizeHexColor(hex, fallback));
        }
        catch
        {
            return (Color)ColorConverter.ConvertFromString(fallback);
        }
    }

    private static Color MixColor(Color baseColor, Color target, double targetWeight)
    {
        var w = Math.Clamp(targetWeight, 0.0, 1.0);
        var b = 1.0 - w;
        return Color.FromRgb(
            (byte)Math.Round(baseColor.R * b + target.R * w),
            (byte)Math.Round(baseColor.G * b + target.G * w),
            (byte)Math.Round(baseColor.B * b + target.B * w));
    }

    private static string ResolveThemeMode(string? theme)
    {
        if (!string.Equals(theme, "System", StringComparison.OrdinalIgnoreCase))
            return string.Equals(theme, "Dark", StringComparison.OrdinalIgnoreCase) ? "Dark" : "Light";

        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int v && v == 0)
                return "Dark";
        }
        catch
        {
        }
        return "Light";
    }

    public static string ResolveAppRoot(string? baseDirectory = null)
    {
        var startDir = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
        var dir = new DirectoryInfo(startDir);
        for (int i = 0; i < 7 && dir is not null; i++)
        {
            if (File.Exists(Path.Combine(dir.FullName, "assets", "interface.json")) ||
                File.Exists(Path.Combine(dir.FullName, "config", "update-pending.json")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return startDir;
    }

    internal static bool ExecutePendingUpdateOrLoadInterface(
        string appRoot,
        bool smokeUiMode,
        UpdateService updateService,
        out InterfaceDocument? interfaceDoc,
        bool dryRunNoStart = false)
    {
        var rollbackStore = updateService.RollbackStore;
        if (!smokeUiMode)
        {
            var interruptedRollback = rollbackStore.TryRollbackIfInterrupted(updateService.PendingStore);
            if (interruptedRollback is not null)
            {
                Trace.WriteLine($"[HAA] {interruptedRollback.Message}");
            }
        }

        if (TryRunPendingUpdateRecovery(appRoot, smokeUiMode, updateService, dryRunNoStart))
        {
            interfaceDoc = null;
            return true;
        }

        var assetsDir = Path.Combine(appRoot, "assets");
        var savedLanguage = PeekSavedUiLanguage(appRoot);
        var interfaceLoader = new InterfaceLoader();

        try
        {
            interfaceDoc = interfaceLoader.Load(assetsDir, savedLanguage, bypassCache: true);
            if (!smokeUiMode && rollbackStore.HasUnconfirmedUpdate)
            {
                ResourceEntryValidator.ValidateDirectory(assetsDir);
                rollbackStore.ConfirmAndCleanup();
            }
            return false;
        }
        catch (Exception loadEx) when (!smokeUiMode && rollbackStore.HasUnconfirmedUpdate)
        {
            var rollback = rollbackStore.RollbackUnconfirmed(loadEx.Message, updateService.PendingStore);
            if (!rollback.RolledBack)
                throw;

            Trace.WriteLine($"[HAA] {rollback.Message}");
            interfaceLoader.ClearCache();
            interfaceDoc = interfaceLoader.Load(assetsDir, savedLanguage, bypassCache: true);
            return false;
        }
    }

    internal static bool TryRunPendingUpdateRecovery(
        string appRoot,
        bool smokeUiMode,
        UpdateService updateService,
        bool dryRunNoStart = false)
    {
        if (smokeUiMode)
            return false;

        if (updateService.Pending is null)
            return false;

        if (!PeekAutoInstallUpdates(appRoot))
            return false;

        try
        {
            return updateService.LaunchPendingUpdate(dryRunNoStart: dryRunNoStart);
        }
        catch
        {
            // Fall through to normal launch if updater launch fails; user can retry in Settings.
            return false;
        }
    }

    internal static bool PeekAutoInstallUpdates(string appRoot)
    {
        try
        {
            var cfgPath = Path.Combine(appRoot, "config", "haa.json");
            if (!File.Exists(cfgPath))
                return true;

            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(cfgPath));
            if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Name.Equals("update", StringComparison.OrdinalIgnoreCase) &&
                        prop.Value.ValueKind == System.Text.Json.JsonValueKind.Object)
                    {
                        foreach (var up in prop.Value.EnumerateObject())
                        {
                            if (up.Name.Equals("autoInstall", StringComparison.OrdinalIgnoreCase) &&
                                up.Value.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
                            {
                                return up.Value.GetBoolean();
                            }
                        }
                    }
                }
            }
        }
        catch
        {
            // Malformed config must never prevent pending update recovery.
        }
        return true;
    }

    private static string PeekSavedUiLanguage(string appRoot)
    {
        try
        {
            var cfgPath = Path.Combine(appRoot, "config", "haa.json");
            if (File.Exists(cfgPath))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(cfgPath));
                if (doc.RootElement.TryGetProperty("ui", out var ui) &&
                    ui.ValueKind == System.Text.Json.JsonValueKind.Object &&
                    ui.TryGetProperty("language", out var lang) &&
                    lang.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    var val = lang.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(val))
                        return val;
                }
            }
        }
        catch
        {
        }
        return "zh_cn";
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            if (_mainViewModel?.Connection.KillAdbOnExit == true)
            {
                var adb = _mainViewModel.Connection.AdbPath;
                if (!string.IsNullOrWhiteSpace(adb) && File.Exists(adb))
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = adb,
                        Arguments = "kill-server",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    };
                    using var proc = Process.Start(psi);
                    proc?.WaitForExit(2000);
                }
            }
        }
        catch { }

        _mainViewModel?.Dispose();
        _singleInstanceGuard?.Dispose();
        _singleInstanceGuard = null;
        base.OnExit(e);
    }
}

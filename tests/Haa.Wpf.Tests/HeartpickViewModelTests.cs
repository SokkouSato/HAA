using System.Text;
using Haa.Core.Config;
using Haa.Core.Emulator;
using Haa.Core.Formation;
using Haa.Core.Interface;
using Haa.Core.Maa;
using Haa.Core.Runner;
using Haa.Core.Tools.Heartpick;
using Haa.Wpf.Infrastructure;
using Haa.Wpf.Tools;
using Haa.Wpf.ViewModels.Tools;

namespace Haa.Wpf.Tests;

public static class HeartpickViewModelTests
{
    public static void Register(TestRunner runner, string repoRoot, InterfaceDocument interfaceDoc)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(interfaceDoc);

        runner.Add("HeartpickVm.Full287ZeroMissingIcons_AndDefaultQuick3To5StarsRunThrough", () =>
        {
            using var harness = CreateHarness(repoRoot, interfaceDoc);
            var vm = harness.Vm;

            // Lazy loading: constructor must NOT load catalog yet
            Assert.False(vm.IsCatalogLoaded, "HeartpickToolViewModel must lazily defer catalog loading until OnActivated.");
            Assert.Equal(HeartpickFormat.ToolId, vm.ToolId);

            vm.OnActivated();
            Assert.True(vm.IsCatalogLoaded);
            Assert.Equal(643, vm.TotalCatalogCount);
            Assert.Equal(287, vm.NamedCharacterCount);
            Assert.Equal(558, vm.LocalIconCoveredCount);
            Assert.Equal(85, vm.PlaceholderOnlyCount);
            Assert.Equal(16, vm.ShowcaseItems.Count);
            Assert.True(vm.ShowcaseItems.All(static item => item.HasLocalIcon));
            Assert.Equal(HeartpickStage.Home, vm.CurrentStage);

            // 1. Full mode: all 287 named characters, 0 missing icons
            vm.StartFullTest(seed: 202601);
            Assert.Equal(HeartpickStage.Question, vm.CurrentStage);
            Assert.Equal(287, vm.ActivePoolCount);
            Assert.NotNull(vm.ActiveRound);
            var catalog = vm.Catalog!;
            int missingInFullPool = vm.ActiveRound!.Pool.Count(id => !catalog.TryGetByStableId(id, out var e) || !e.HasLocalIcon);
            Assert.Equal(0, missingInFullPool, "287 named character full mode must have 0 missing icons.");

            // Exercise Pick, Like, Tie, Indifferent, Skip
            Assert.True(vm.CurrentQuestionCards.Count >= 2);
            vm.PickCandidate(vm.CurrentQuestionCards[0].StableId);
            vm.LikeAllCommand.Execute(null);
            vm.TieAllCommand.Execute(null);
            vm.IndifferentAllCommand.Execute(null);
            vm.SkipQuestionCommand.Execute(null);
            Assert.Equal(5, vm.AnsweredCount);
            Assert.Equal(4, vm.RatedCount);
            Assert.True(vm.CanFinishEarly);

            vm.FinishEarly();
            Assert.Equal(HeartpickStage.Board, vm.CurrentStage);
            Assert.True(vm.CanRefine);
            Assert.True(vm.BoardRows.Count > 0);
            Assert.True(vm.BoardRows.All(static r => r.HasLocalIcon), "Every board row from 287 named mode must have a local icon.");

            // 2. Quick mode default 3-5 stars run through to automatic completion
            vm.ReturnToHome();
            vm.OpenQuickSetup();
            Assert.Equal(HeartpickStage.SelectPool, vm.CurrentStage);
            Assert.True(vm.IsQuickSetup);
            Assert.True(vm.QuickStar5 && vm.QuickStar4 && vm.QuickStar3);
            Assert.False(vm.QuickStar2 || vm.QuickStar1);
            vm.QuickStar5 = vm.QuickStar4 = vm.QuickStar3 = false;
            Assert.False(vm.StartQuickTestCommand.CanExecute(null));
            vm.QuickStar5 = vm.QuickStar4 = vm.QuickStar3 = true;
            Assert.True(vm.StartQuickTestCommand.CanExecute(null));

            vm.StartQuickTest(seed: 202602);
            Assert.Equal(HeartpickStage.Question, vm.CurrentStage);
            Assert.Equal(50, vm.ActivePoolCount);

            int safety = 0;
            while (vm.CurrentStage == HeartpickStage.Question && safety < 100)
            {
                vm.PickCandidate(vm.CurrentQuestionCards[0].StableId);
                safety++;
            }

            Assert.Equal(HeartpickStage.Board, vm.CurrentStage);
            Assert.True(vm.CanRefine);
            Assert.Equal(50, vm.BoardRows.Count);
            Assert.Equal("#1", vm.BoardRows[0].RankText);
            Assert.True(vm.BoardRows[0].Score.HasValue);
            Assert.True(vm.BoardRows[0].Range.HasValue);
            Assert.Contains(".", vm.BoardRows[0].ScoreText);
        });

        runner.Add("HeartpickVm.CustomFilter_LowStarGuildSchoolKeyword_And85PlaceholderBadges", () =>
        {
            using var harness = CreateHarness(repoRoot, interfaceDoc);
            var vm = harness.Vm;
            vm.OnActivated();

            vm.OpenCustomSetup();
            Assert.Equal(HeartpickStage.SelectPool, vm.CurrentStage);
            Assert.True(vm.IsCustomSetup);

            // All 643 entries shown by default; 85 placeholder items all have HasLocalIcon == false and non-empty BadgeText
            Assert.Equal(643, vm.FilteredCustomCount);
            var placeholders = vm.FilteredCustomItems.Where(static i => !i.HasLocalIcon).ToList();
            Assert.Equal(85, placeholders.Count);
            foreach (var p in placeholders)
            {
                Assert.False(p.HasLocalIcon);
                Assert.False(string.IsNullOrWhiteSpace(p.BadgeText), $"Placeholder '{p.StableId}' must have non-empty BadgeText.");
            }

            // Guilds (21 + All) and Schools (28 + All)
            Assert.Equal(22, vm.GuildOptions.Count);
            Assert.Equal(29, vm.SchoolOptions.Count);

            // Filter by 1-2 stars
            vm.CustomStar1 = true;
            vm.CustomStar2 = true;
            Assert.True(vm.FilteredCustomCount > 0 && vm.FilteredCustomCount < 643);
            Assert.True(vm.FilteredCustomItems.Any(static i => i.StableId == "goblin:fire"));

            // Filter by guild + school + keyword (Chinese / Japanese / English / alias)
            vm.ResetCustomFilters();
            Assert.Equal(643, vm.FilteredCustomCount);

            vm.SelectedGuild = vm.GuildOptions.First(o => o.Key == "summoners");
            vm.SelectedSchool = vm.SchoolOptions.First(o => o.Key == "shinjuku");
            Assert.True(vm.FilteredCustomCount > 0 && vm.FilteredCustomCount < 100);

            vm.SearchQuery = "森高"; // alias for moritaka
            Assert.Equal(1, vm.FilteredCustomCount);
            Assert.Equal("moritaka", vm.FilteredCustomItems[0].StableId);

            // Select moritaka + invert/clear/select-all checks, then build custom pool with unmapped legacy_v1 entries
            vm.SelectAllFilteredCommand.Execute(null);
            Assert.Equal(1, vm.SelectedCustomCount);
            vm.InvertFilteredSelectionCommand.Execute(null);
            Assert.Equal(0, vm.SelectedCustomCount);

            vm.ResetCustomFilters();
            vm.FilteredCustomItems.First(i => i.StableId == "moritaka").IsSelected = true;
            vm.FilteredCustomItems.First(i => i.StableId == "goblin:fire").IsSelected = true;
            vm.FilteredCustomItems.First(i => i.StableId == "legacy_v1:309").IsSelected = true;
            Assert.Equal(3, vm.SelectedCustomCount);
            Assert.True(vm.CanStartCustomTest);

            vm.StartCustomTest(seed: 777);
            Assert.Equal(HeartpickStage.Question, vm.CurrentStage);
            Assert.Equal(3, vm.ActivePoolCount);

            // Answer all 3 pairwise questions to ensure placeholder card is rendered cleanly in Question & Board
            bool sawPlaceholderInQuestion = false;
            for (int step = 0; step < 3 && vm.CurrentStage == HeartpickStage.Question; step++)
            {
                foreach (var card in vm.CurrentQuestionCards)
                {
                    if (card.StableId == "legacy_v1:309")
                    {
                        sawPlaceholderInQuestion = true;
                        Assert.False(card.HasLocalIcon);
                        Assert.False(string.IsNullOrWhiteSpace(card.BadgeText));
                    }
                }
                vm.PickCandidate(vm.CurrentQuestionCards[0].StableId);
            }

            Assert.True(sawPlaceholderInQuestion, "Custom round with legacy_v1:309 must show placeholder card during questions.");
            Assert.Equal(HeartpickStage.Board, vm.CurrentStage);
            var placeholderRow = vm.BoardRows.FirstOrDefault(r => r.StableId == "legacy_v1:309");
            Assert.NotNull(placeholderRow);
            Assert.False(placeholderRow!.HasLocalIcon);
            Assert.False(string.IsNullOrWhiteSpace(placeholderRow.BadgeText));
        });

        runner.Add("HeartpickVm.AnswerUndo_RestartBreakpointResume_FinishAndRefine", () =>
        {
            var tempConfigDir = Path.Combine(Path.GetTempPath(), $"haa-hp-resume-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempConfigDir);
            try
            {
                var stateStore = new JsonToolStateStore(tempConfigDir);
                var expectedPath = stateStore.GetToolStatePath(HeartpickFormat.ToolId);

                // Session 1: start, answer 2, undo 1, save & return home
                int savedSeed;
                IReadOnlyList<string> expectedPool;
                using (var h1 = CreateHarness(repoRoot, interfaceDoc, existingStore: stateStore))
                {
                    h1.Vm.OnActivated();
                    h1.Vm.OpenQuickSetup();
                    h1.Vm.StartQuickTest(seed: 90909);

                    Assert.Equal(0, h1.Vm.AnsweredCount);
                    Assert.False(h1.Vm.CanUndo);

                    var q0First = h1.Vm.CurrentQuestionCards[0].StableId;
                    h1.Vm.PickCandidate(q0First);
                    Assert.Equal(1, h1.Vm.AnsweredCount);
                    Assert.True(h1.Vm.CanUndo);

                    h1.Vm.LikeAllCommand.Execute(null);
                    Assert.Equal(2, h1.Vm.AnsweredCount);

                    h1.Vm.UndoLastAnswer();
                    Assert.Equal(1, h1.Vm.AnsweredCount);

                    savedSeed = h1.Vm.ActiveRound!.Seed;
                    expectedPool = [.. h1.Vm.ActiveRound.Pool];
                    h1.Vm.SaveAndReturnHome();
                    Assert.Equal(HeartpickStage.Home, h1.Vm.CurrentStage);
                    Assert.True(h1.Vm.HasDraft);
                    Assert.True(File.Exists(expectedPath), "Draft must be persisted to config/tools/heartpick.json.");
                }

                // Session 2: brand-new VM restores draft from disk, finishes, and enters Refine
                using (var h2 = CreateHarness(repoRoot, interfaceDoc, existingStore: stateStore))
                {
                    h2.Vm.OnActivated();
                    Assert.True(h2.Vm.HasDraft);
                    Assert.True(h2.Vm.ResumeDraftCommand.CanExecute(null));

                    h2.Vm.ResumeDraft();
                    Assert.Equal(HeartpickStage.Question, h2.Vm.CurrentStage);
                    Assert.Equal(1, h2.Vm.AnsweredCount);
                    Assert.Equal(savedSeed, h2.Vm.ActiveRound!.Seed);
                    Assert.Equal(expectedPool.Count, h2.Vm.ActiveRound.Pool.Count);
                    Assert.Equal(expectedPool[0], h2.Vm.ActiveRound.Pool[0]);

                    // Answer one more and finish early
                    h2.Vm.PickCandidate(h2.Vm.CurrentQuestionCards[0].StableId);
                    Assert.Equal(2, h2.Vm.AnsweredCount);
                    h2.Vm.FinishEarly();

                    Assert.Equal(HeartpickStage.Board, h2.Vm.CurrentStage);
                    Assert.False(h2.Vm.HasDraft);
                    Assert.True(h2.Vm.HasLastResult);
                    Assert.True(h2.Vm.CanRefine);

                    // Enter Refine mode
                    h2.Vm.StartRefine();
                    Assert.Equal(HeartpickStage.Question, h2.Vm.CurrentStage);
                    Assert.Equal(HeartpickRoundType.Refine, h2.Vm.ActiveRound!.Type);
                    Assert.Equal(2, h2.Vm.CurrentQuestionCards.Count);

                    h2.Vm.PickCandidate(h2.Vm.CurrentQuestionCards[0].StableId);
                    Assert.Equal(3, h2.Vm.AnsweredCount);
                    h2.Vm.FinishEarly();
                    Assert.Equal(HeartpickStage.Board, h2.Vm.CurrentStage);
                }
            }
            finally
            {
                try { if (Directory.Exists(tempConfigDir)) Directory.Delete(tempConfigDir, true); } catch { }
            }
        });

        runner.AddAsync("HeartpickVm.ExportPng_CancelSaveAndReopenLastBoard", async () =>
        {
            using var harness = CreateHarness(repoRoot, interfaceDoc);
            var vm = harness.Vm;
            vm.OnActivated();
            Assert.False(vm.ExportBoardImageCommand.CanExecute(null));
            vm.OpenCustomSetup();
            vm.FilteredCustomItems.First(i => i.StableId == "moritaka").IsSelected = true;
            vm.FilteredCustomItems.First(i => i.StableId == "legacy_v1:309").IsSelected = true;
            vm.StartCustomTest(seed: 555);
            vm.PickCandidate("moritaka");
            Assert.True(vm.ExportBoardImageCommand.CanExecute(null));
            Assert.Equal(2, vm.BoardRows.Count);
            Assert.True(vm.BoardRows.Any(r => r.Icon is not null));
            Assert.True(vm.BoardRows.Any(r => r.Icon is null && r.BadgeText.Length > 0));

            await vm.ExportBoardImageCommand.ExecuteAsync();
            Assert.Equal(0, harness.Dialogs.Toasts.Count);
            var path = Path.Combine(harness.TempDir, "ranking.png");
            harness.Dialogs.NextSaveFile = path;
            await vm.ExportBoardImageCommand.ExecuteAsync();
            Assert.True(File.Exists(path), "Expected an exported PNG.");
            using var stream = File.OpenRead(path);
            var image = new System.Windows.Media.Imaging.PngBitmapDecoder(stream,
                System.Windows.Media.Imaging.BitmapCreateOptions.None,
                System.Windows.Media.Imaging.BitmapCacheOption.OnLoad).Frames.Single();
            Assert.True(image.PixelWidth >= 1000 && image.PixelHeight >= 400);
            Assert.Equal(1, harness.Dialogs.Toasts.Count);
            Assert.True(vm.CanRefine);

            vm.ReturnToHome();
            Assert.False(vm.ExportBoardImageCommand.CanExecute(null));
            vm.ViewLastBoardCommand.Execute(null);
            Assert.True(vm.ExportBoardImageCommand.CanExecute(null));
            Assert.Equal(2, vm.BoardRows.Count);
        });

        runner.Add("HeartpickVm.CorruptStateFile_DegradesCleanly_AndCatalogInvalidationReloads", () =>
        {
            var tempConfigDir = Path.Combine(Path.GetTempPath(), $"haa-hp-corrupt-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempConfigDir);
            try
            {
                var stateStore = new JsonToolStateStore(tempConfigDir);
                var statePath = stateStore.GetToolStatePath(HeartpickFormat.ToolId);

                // Case 1: syntactically broken JSON in config/tools/heartpick.json
                File.WriteAllText(statePath, "{ broken heartpick json !!!", Encoding.UTF8);
                using (var h1 = CreateHarness(repoRoot, interfaceDoc, existingStore: stateStore))
                {
                    h1.Vm.OnActivated();
                    Assert.Equal(HeartpickStage.Home, h1.Vm.CurrentStage);
                    Assert.False(h1.Vm.HasDraft);
                    Assert.False(h1.Vm.HasLastResult);
                    Assert.True(h1.Vm.IsCatalogLoaded);
                }

                // Case 2: semantically corrupt draft (single-character pool) degrades gracefully
                File.WriteAllText(
                    statePath,
                    """{"format":"heartpick-haa-v2","schemaVersion":2,"draft":{"pool":["only_one"],"log":[],"finished":false}}""",
                    Encoding.UTF8);
                using (var h2 = CreateHarness(repoRoot, interfaceDoc, existingStore: stateStore))
                {
                    h2.Vm.OnActivated();
                    Assert.Equal(HeartpickStage.Home, h2.Vm.CurrentStage);
                    Assert.False(h2.Vm.HasDraft);
                    Assert.False(h2.Vm.HasLastResult);

                    // CatalogInvalidated marks catalog dirty and reloads cleanly on next OnActivated
                    Assert.False(h2.Vm.NeedsCatalogReload);
                    h2.CatalogService.Invalidate();
                    Assert.True(h2.Vm.NeedsCatalogReload);

                    h2.Vm.OnDeactivated();
                    h2.Vm.OnActivated();
                    Assert.False(h2.Vm.NeedsCatalogReload);
                    Assert.Equal(643, h2.Vm.TotalCatalogCount);
                }
            }
            finally
            {
                try { if (Directory.Exists(tempConfigDir)) Directory.Delete(tempConfigDir, true); } catch { }
            }
        });
    }

    private sealed class HeartpickTestHarness : IDisposable
    {
        public required string TempDir { get; init; }
        public required FakeDialogService Dialogs { get; init; }
        public required CharacterCatalogService CatalogService { get; init; }
        public required HeartpickToolViewModel Vm { get; init; }

        public void Dispose()
        {
            Vm.Dispose();
            try { if (Directory.Exists(TempDir)) Directory.Delete(TempDir, true); } catch { }
        }
    }

    private static HeartpickTestHarness CreateHarness(
        string repoRoot,
        InterfaceDocument interfaceDoc,
        IToolStateStore? existingStore = null)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"haa-hp-vm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var dialogs = new FakeDialogService();
        var env = new FakeEmulatorEnv();
        var session = new FakeSession();
        var configStore = new ConfigStore(tempDir, interfaceDoc, TimeSpan.FromMilliseconds(20));
        var discovery = new EmulatorDiscovery(env);
        var retentionPolicy = DebugRetentionPolicyService.FromAppRoot(configStore, tempDir);
        var connectBuilder = new MaaConnectOptionsBuilder(discovery);
        var catalogService = new CharacterCatalogService(repoRoot);
        var store = existingStore ?? new JsonToolStateStore(Path.Combine(tempDir, "config", "tools"));
        var readModel = new DeviceConnectionReadModel(new Haa.Wpf.ViewModels.ConnectionViewModel(
            configStore, interfaceDoc, discovery, new FakeRuntimeFactory(session), new ImmediateDispatcher(), dialogs));

        var ctx = new ToolHostContext(
            readModel,
            connectBuilder,
            () => session,
            retentionPolicy,
            catalogService,
            store,
            dialogs,
            new ImmediateDispatcher(),
            repoRoot);

        var vm = new HeartpickToolViewModel(ctx);
        return new HeartpickTestHarness
        {
            TempDir = tempDir,
            Dialogs = dialogs,
            CatalogService = catalogService,
            Vm = vm
        };
    }
}

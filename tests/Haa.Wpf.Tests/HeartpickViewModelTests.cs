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
            Assert.False(vm.IsReadOnlyBoard);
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
            Assert.False(vm.ShowCoverageNotice, "Coverage notice should be hidden when only 3-5 stars are checked in Quick mode.");

            // Toggling 1-2 star reveals lightweight 558/643 coverage notice
            vm.QuickStar2 = true;
            Assert.True(vm.ShowCoverageNotice);
            Assert.Contains("558/643", vm.CoverageNoticeText);
            Assert.Contains("287", vm.CoverageNoticeText);
            vm.QuickStar2 = false;
            Assert.False(vm.ShowCoverageNotice);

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
            Assert.False(vm.IsReadOnlyBoard);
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
            Assert.True(vm.ShowCoverageNotice, "Custom setup must display coverage notice banner.");
            Assert.Contains("558/643", vm.CoverageNoticeText);

            // All 643 entries shown by default; 85 placeholder items all have HasLocalIcon == false and non-empty BadgeText
            Assert.Equal(643, vm.FilteredCustomCount);
            var placeholders = vm.FilteredCustomItems.Where(static i => !i.HasLocalIcon).ToList();
            Assert.Equal(85, placeholders.Count);
            foreach (var p in placeholders)
            {
                Assert.False(p.HasLocalIcon);
                Assert.False(string.IsNullOrWhiteSpace(p.BadgeText), $"Placeholder '{p.StableId}' must have non-empty BadgeText.");
                Assert.Equal("无本地头像", p.NoLocalIconTag);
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
                        Assert.Equal("无本地头像", card.NoLocalIconTag);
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

        runner.Add("HeartpickVm.V1Import_Id317AndUnmapped_ReadOnlyProtection_AndRejectNewCharV1Export", () =>
        {
            using var harness = CreateHarness(repoRoot, interfaceDoc);
            var vm = harness.Vm;
            vm.OnActivated();

            // 1. Valid v1 archive with id=317 (哥布林（火）) + id=346 (美人鱼（冥）) + unmapped 309/605
            const string validV1 = """
            {
              "format": "heartpick-round-v1",
              "catalog": 643,
              "pool": [0, 309, 317, 346, 605],
              "seed": 317346,
              "mode": "full",
              "policy": 1,
              "type": "custom",
              "start": 0,
              "end": 10,
              "finished": true,
              "log": [
                { "ids": [317, 346], "kind": "best", "best": 317, "worst": null, "duel": true },
                { "ids": [309, 605], "kind": "best", "best": 309, "worst": null, "duel": true },
                { "ids": [0, 317], "kind": "best", "best": 317, "worst": null, "duel": true },
                { "ids": [0, 309], "kind": "best", "best": 0, "worst": null, "duel": true }
              ],
              "ranking": [
                { "rank": 1, "id": 317, "name": "哥布林（火）", "score": 0.72, "range": [1, 2] },
                { "rank": 2, "id": 0, "name": "戌孝", "score": 0.25, "range": [1, 3] },
                { "rank": 3, "id": 309, "name": "Wyrm", "score": 0.10, "range": [2, 4] },
                { "rank": 4, "id": 605, "name": "Lil' Salomon", "score": -0.35, "range": [3, 5] },
                { "rank": 5, "id": 346, "name": "美人鱼（冥）", "score": -0.72, "range": [4, 5] }
              ]
            }
            """;

            var okImport = vm.ImportArchiveJson(validV1);
            Assert.Equal(HeartpickImportMode.FullEditable, okImport.Mode);
            Assert.Equal(HeartpickStage.Board, vm.CurrentStage);
            Assert.False(vm.IsReadOnlyBoard);
            Assert.True(vm.CanRefine);
            Assert.True(vm.StartRefineCommand.CanExecute(null));

            var goblinRow = vm.BoardRows.FirstOrDefault(r => r.StableId == "goblin:fire");
            var mermaidRow = vm.BoardRows.FirstOrDefault(r => r.StableId == "mermaid:dark");
            var wyrmRow = vm.BoardRows.FirstOrDefault(r => r.StableId == "legacy_v1:309");
            var salomonRow = vm.BoardRows.FirstOrDefault(r => r.StableId == "legacy_v1:605");
            Assert.NotNull(goblinRow);
            Assert.Equal("哥布林（火）", goblinRow!.DisplayName);
            Assert.True(goblinRow.HasLocalIcon);
            Assert.NotNull(mermaidRow);
            Assert.Equal("美人鱼（冥）", mermaidRow!.DisplayName);
            Assert.NotNull(wyrmRow);
            Assert.Equal("Wyrm", wyrmRow!.DisplayName);
            Assert.False(wyrmRow.HasLocalIcon);
            Assert.False(string.IsNullOrWhiteSpace(wyrmRow.BadgeText));
            Assert.NotNull(salomonRow);
            Assert.Equal("Lil' Salomon", salomonRow!.DisplayName);

            // Exporting back to v1 and v2 succeeds cleanly
            Assert.True(vm.TryExportCurrentBoardAsV1(out var exportedV1, out var v1Err, out _));
            Assert.True(v1Err is null);
            Assert.Contains("317", exportedV1);
            Assert.True(vm.TryExportCurrentBoardAsV2(out var exportedV2));
            Assert.Contains("heartpick-haa-v2", exportedV2);

            // 2. Name-tampered v1 -> ReadOnlyIdentityMismatch protection banner & CanRefine == false
            const string tamperedV1 = """
            {
              "format": "heartpick-round-v1",
              "catalog": 643,
              "pool": [0, 317],
              "seed": 111,
              "mode": "full",
              "policy": 1,
              "type": "custom",
              "start": 0,
              "end": 1,
              "finished": true,
              "log": [
                { "ids": [0, 317], "kind": "best", "best": 317, "worst": null, "duel": true }
              ],
              "ranking": [
                { "rank": 1, "id": 317, "name": "美人鱼（冥）", "score": 0.35, "range": [1, 2] },
                { "rank": 2, "id": 0, "name": "戌孝", "score": -0.35, "range": [1, 2] }
              ]
            }
            """;

            var tamperedResult = vm.ImportArchiveJson(tamperedV1);
            Assert.Equal(HeartpickImportMode.ReadOnlyIdentityMismatch, tamperedResult.Mode);
            Assert.Equal(HeartpickStage.Board, vm.CurrentStage);
            Assert.True(vm.IsReadOnlyBoard);
            Assert.False(vm.CanRefine);
            Assert.False(vm.StartRefineCommand.CanExecute(null));
            Assert.False(vm.CanExportBoard);
            Assert.False(string.IsNullOrWhiteSpace(vm.ReadOnlyBannerTitle));
            Assert.False(string.IsNullOrWhiteSpace(vm.ReadOnlyBannerMessage));
            Assert.Equal(HeartpickCodecErrors.IdentityNameMismatch, vm.ReadOnlyReasonCode);
            Assert.Equal(2, vm.BoardRows.Count);
            Assert.Equal("美人鱼（冥）", vm.BoardRows[0].DisplayName);

            // 3. Non-643 catalog v1 -> ReadOnlySnapshot protection banner & CanRefine == false
            const string wrongCatalogV1 = """
            {
              "format": "heartpick-round-v1",
              "catalog": 644,
              "pool": [0, 1],
              "seed": 222,
              "mode": "full",
              "policy": 1,
              "type": "custom",
              "start": 0,
              "end": 1,
              "finished": true,
              "log": [
                { "ids": [0, 1], "kind": "best", "best": 0, "worst": null, "duel": true }
              ],
              "ranking": [
                { "rank": 1, "id": 0, "name": "戌孝", "score": 0.35, "range": [1, 2] },
                { "rank": 2, "id": 1, "name": "志郎", "score": -0.35, "range": [1, 2] }
              ]
            }
            """;

            var wrongCatResult = vm.ImportArchiveJson(wrongCatalogV1);
            Assert.Equal(HeartpickImportMode.ReadOnlySnapshot, wrongCatResult.Mode);
            Assert.True(vm.IsReadOnlyBoard);
            Assert.False(vm.CanRefine);
            Assert.False(vm.StartRefineCommand.CanExecute(null));
            Assert.Equal(HeartpickCodecErrors.UnsupportedV1CatalogSize, vm.ReadOnlyReasonCode);
            Assert.Contains("643", vm.ReadOnlyBannerMessage);

            // 4. Future new character without LegacyV1Index refuses v1 export with UNMAPPABLE_NEW_CHARACTERS
            var extendedEntries = vm.Catalog!.Entries.ToList();
            extendedEntries.Add(new HeartpickCharacterEntry(
                StableId: "future_new_hero",
                LegacyV1Index: null,
                Group: "named",
                HaaKey: "future_new_hero",
                Named: true,
                Base: true,
                Name: "Future New Hero",
                Cn: "未来新角色",
                Jp: "",
                Aliases: [],
                Guilds: ["summoners"],
                Schools: ["shinjuku"],
                Cards: [new HeartpickCardVariant(5, "world", "magic")]));
            var extendedCatalog = HeartpickCatalog.FromEntries(
                extendedEntries,
                catalogRevision: "v1-643+future",
                legacyV1CatalogSize: HeartpickFormat.LegacyV1CatalogSize);
            vm.SetCatalogForTest(extendedCatalog);

            vm.OpenCustomSetup();
            vm.ClearCustomSelection();
            vm.FilteredCustomItems.First(i => i.StableId == "moritaka").IsSelected = true;
            vm.FilteredCustomItems.First(i => i.StableId == "future_new_hero").IsSelected = true;
            vm.StartCustomTest(seed: 555);
            vm.PickCandidate(vm.CurrentQuestionCards[0].StableId);
            Assert.Equal(HeartpickStage.Board, vm.CurrentStage);

            bool exportedFutureV1 = vm.TryExportCurrentBoardAsV1(out string blockedJson, out string? blockedErr, out string blockedMsg);
            Assert.False(exportedFutureV1);
            Assert.Equal("", blockedJson);
            Assert.Equal(HeartpickCodecErrors.UnmappableNewCharacters, blockedErr);
            Assert.Contains("v2", blockedMsg);

            // Command path must also refuse without writing a file
            var blockedPath = Path.Combine(harness.TempDir, "should_not_exist_v1.json");
            harness.Dialogs.NextSaveFile = blockedPath;
            vm.ExportV1Command.Execute(null);
            Assert.False(File.Exists(blockedPath), "ExportV1Command must not write a file when UNMAPPABLE_NEW_CHARACTERS occurs.");
            Assert.Equal(HeartpickCodecErrors.UnmappableNewCharacters, vm.LastExportErrorCode);

            // Native v2 export still succeeds for the new character!
            Assert.True(vm.TryExportCurrentBoardAsV2(out string futureV2));
            Assert.Contains("future_new_hero", futureV2);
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

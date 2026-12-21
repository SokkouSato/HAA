using System.Text.Json;
using Haa.Core.Config;
using Haa.Core.Tools.Heartpick;

namespace Haa.Core.Tests;

public static class HeartpickCompatibilityTests
{
    public static void Register(TestRunner runner)
    {
        ArgumentNullException.ThrowIfNull(runner);

        runner.Add("HeartpickCompat.V1Import_Id317_IsGoblinFire_NotMermaidDark", () =>
        {
            var catalog = BuildTestV1Catalog643();

            // Craft a genuine heartpick-round-v1 archive containing id=317 (goblin:fire, 哥布林（火）)
            // and id=346 (mermaid:dark, 美人鱼（冥）) alongside id=0 (moritaka) and id=1 (shirou).
            const string v1Json = """
            {
              "format": "heartpick-round-v1",
              "catalog": 643,
              "pool": [0, 1, 317, 346],
              "seed": 123456,
              "mode": "full",
              "policy": 1,
              "type": "custom",
              "start": 0,
              "end": 6,
              "finished": true,
              "log": [
                { "ids": [317, 346], "kind": "best", "best": 317, "worst": null, "duel": true },
                { "ids": [0, 317], "kind": "best", "best": 317, "worst": null, "duel": true },
                { "ids": [1, 346], "kind": "best", "best": 1, "worst": null, "duel": true },
                { "ids": [0, 1], "kind": "best", "best": 0, "worst": null, "duel": true }
              ],
              "ranking": [
                { "rank": 1, "id": 317, "name": "哥布林（火）", "score": 0.65, "range": [1, 2] },
                { "rank": 2, "id": 0, "name": "戌孝", "score": 0.12, "range": [1, 3] },
                { "rank": 3, "id": 1, "name": "志郎", "score": -0.10, "range": [2, 4] },
                { "rank": 4, "id": 346, "name": "美人鱼（冥）", "score": -0.67, "range": [3, 4] }
              ]
            }
            """;

            var imported = HeartpickRoundCodec.ImportV1(v1Json, catalog);
            Assert.Equal(HeartpickImportMode.FullEditable, imported.Mode);
            Assert.True(imported.CanRefine);
            Assert.NotNull(imported.Round);

            var round = imported.Round!;
            Assert.Equal("moritaka", round.Pool[0]);
            Assert.Equal("shirou", round.Pool[1]);
            Assert.Equal("goblin:fire", round.Pool[2]);
            Assert.Equal("mermaid:dark", round.Pool[3]);
            Assert.Equal("goblin:fire", round.Log[0].Best);
            Assert.False(string.Equals(round.Log[0].Best, "mermaid:dark", StringComparison.Ordinal));

            var standings = HeartpickEngine.Standings(round, catalog);
            Assert.Equal("goblin:fire", standings[0].StableId);
            Assert.Equal("哥布林（火）", standings[0].DisplayName);
            Assert.Equal(317, standings[0].LegacyV1Index);
            Assert.Equal("mermaid:dark", standings[^1].StableId);
            Assert.Equal("美人鱼（冥）", standings[^1].DisplayName);
            Assert.Equal(346, standings[^1].LegacyV1Index);

            // Re-export back to v1: indices 317 and 346 must round-trip with 0 drift
            Assert.True(HeartpickRoundCodec.TryExportV1(round, catalog, out string exportedJson, out var err));
            Assert.Null(err);

            using var doc = JsonDocument.Parse(exportedJson);
            var poolIds = doc.RootElement.GetProperty("pool").EnumerateArray().Select(static e => e.GetInt32()).ToArray();
            Assert.Equal(0, poolIds[0]);
            Assert.Equal(1, poolIds[1]);
            Assert.Equal(317, poolIds[2]);
            Assert.Equal(346, poolIds[3]);
            Assert.Equal(317, doc.RootElement.GetProperty("log")[0].GetProperty("best").GetInt32());
        });

        runner.Add("HeartpickCompat.V1RoundTrip_Unmapped85Entries_ConserveIdsAndScores", () =>
        {
            var catalog = BuildTestV1Catalog643();

            // Pool mixes matched entries (0, 317) and multiple unmapped legacy_v1 entries (309, 563, 605, 642)
            const string v1Json = """
            {
              "format": "heartpick-round-v1",
              "catalog": 643,
              "pool": [0, 309, 317, 563, 605, 642],
              "seed": 54321,
              "mode": "top",
              "policy": 2,
              "type": "quick",
              "start": 0,
              "end": 6,
              "finished": true,
              "log": [
                { "ids": [0, 309, 317], "kind": "best", "best": 309, "worst": null, "duel": false },
                { "ids": [563, 605, 642], "kind": "best", "best": 605, "worst": null, "duel": false },
                { "ids": [309, 605], "kind": "tie", "feeling": "like", "best": null, "worst": null, "duel": true },
                { "ids": [563, 642], "kind": "best", "best": 642, "worst": null, "duel": true }
              ],
              "ranking": [
                { "rank": 1, "id": 309, "name": "Wyrm", "score": 0.80, "range": [1, 3] },
                { "rank": 2, "id": 605, "name": "Lil' Salomon", "score": 0.78, "range": [1, 3] },
                { "rank": 3, "id": 642, "name": "Nether Lucky Cat", "score": 0.15, "range": [2, 5] },
                { "rank": 4, "id": 0, "name": "戌孝", "score": -0.25, "range": [3, 6] },
                { "rank": 5, "id": 317, "name": "哥布林（火）", "score": -0.25, "range": [3, 6] },
                { "rank": 6, "id": 563, "name": "Red Ghost", "score": -0.60, "range": [4, 6] }
              ]
            }
            """;

            var imported = HeartpickRoundCodec.ImportV1(v1Json, catalog);
            Assert.Equal(HeartpickImportMode.FullEditable, imported.Mode);
            Assert.Equal(4, imported.UnmappedLegacyCount);
            Assert.NotNull(imported.Round);

            var round = imported.Round!;
            Assert.Equal("legacy_v1:309", round.Pool[1]);
            Assert.Equal("legacy_v1:563", round.Pool[3]);
            Assert.Equal("legacy_v1:605", round.Pool[4]);
            Assert.Equal("legacy_v1:642", round.Pool[5]);

            var standings1 = HeartpickEngine.Standings(round, catalog);
            Assert.Equal(6, standings1.Count);
            Assert.True(standings1.Any(r => r.StableId == "legacy_v1:309" && r.DisplayName == "Wyrm" && r.Score.HasValue));
            Assert.True(standings1.Any(r => r.StableId == "legacy_v1:605" && r.DisplayName == "Lil' Salomon" && r.Score.HasValue));

            // Re-export to v1 and re-import: 100% index and score conservation
            Assert.True(HeartpickRoundCodec.TryExportV1(round, catalog, out string reexported, out var err));
            Assert.Null(err);

            using var doc = JsonDocument.Parse(reexported);
            var exportedPool = doc.RootElement.GetProperty("pool").EnumerateArray().Select(static e => e.GetInt32()).ToArray();
            int[] expectedPool = [0, 309, 317, 563, 605, 642];
            for (int i = 0; i < expectedPool.Length; i++)
                Assert.Equal(expectedPool[i], exportedPool[i]);

            var reimported = HeartpickRoundCodec.ImportV1(reexported, catalog);
            Assert.Equal(HeartpickImportMode.FullEditable, reimported.Mode);
            var standings2 = HeartpickEngine.Standings(reimported.Round!, catalog);
            Assert.Equal(standings1.Count, standings2.Count);
            for (int i = 0; i < standings1.Count; i++)
            {
                Assert.Equal(standings1[i].StableId, standings2[i].StableId);
                Assert.Equal(standings1[i].Rank, standings2[i].Rank);
                Assert.True(Math.Abs((standings1[i].Score ?? 0) - (standings2[i].Score ?? 0)) < 1e-12);
            }
        });

        runner.Add("HeartpickCompat.V1Import_NameTampering_DowngradesToReadOnlyIdentityMismatch", () =>
        {
            var catalog = BuildTestV1Catalog643();

            // Tamper id=317 name from "哥布林（火）" to "美人鱼（冥）"
            const string tamperedJson = """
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

            var result = HeartpickRoundCodec.ImportV1(tamperedJson, catalog);
            Assert.Equal(HeartpickImportMode.ReadOnlyIdentityMismatch, result.Mode);
            Assert.Equal(HeartpickCodecErrors.IdentityNameMismatch, result.ErrorCode);
            Assert.False(result.CanRefine);
            Assert.False(result.CanResume);
            Assert.Null(result.Round);
            Assert.NotNull(result.Snapshot);
            Assert.Equal(2, result.Snapshot!.Rows.Count);
            Assert.Equal("美人鱼（冥）", result.Snapshot.Rows[0].Name);
            Assert.Equal(1, result.Mismatches.Count);
            Assert.Equal(317, result.Mismatches[0].LegacyId);
        });

        runner.Add("HeartpickCompat.V1Import_IndexClosureViolation_DowngradesToReadOnlyIdentityMismatch", () =>
        {
            var catalog = BuildTestV1Catalog643();

            // log[0].best=346 is NOT in pool [0, 317]
            const string brokenClosureJson = """
            {
              "format": "heartpick-round-v1",
              "catalog": 643,
              "pool": [0, 317],
              "seed": 222,
              "mode": "full",
              "policy": 1,
              "type": "custom",
              "start": 0,
              "end": 1,
              "finished": true,
              "log": [
                { "ids": [0, 317], "kind": "best", "best": 346, "worst": null, "duel": true }
              ],
              "ranking": [
                { "rank": 1, "id": 317, "name": "哥布林（火）", "score": 0.35, "range": [1, 2] }
              ]
            }
            """;

            var result = HeartpickRoundCodec.ImportV1(brokenClosureJson, catalog);
            Assert.Equal(HeartpickImportMode.ReadOnlyIdentityMismatch, result.Mode);
            Assert.Equal(HeartpickCodecErrors.IndexClosureViolation, result.ErrorCode);
            Assert.False(result.CanRefine);
            Assert.False(result.CanResume);
            Assert.Null(result.Round);
            Assert.True(result.Mismatches.Count >= 1);
        });

        runner.Add("HeartpickCompat.V1Import_CatalogNot643_DowngradesToReadOnlySnapshot", () =>
        {
            var catalog = BuildTestV1Catalog643();

            const string wrongCatalogSizeJson = """
            {
              "format": "heartpick-round-v1",
              "catalog": 644,
              "pool": [0, 1],
              "seed": 333,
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

            var result = HeartpickRoundCodec.ImportV1(wrongCatalogSizeJson, catalog);
            Assert.Equal(HeartpickImportMode.ReadOnlySnapshot, result.Mode);
            Assert.Equal(HeartpickCodecErrors.UnsupportedV1CatalogSize, result.ErrorCode);
            Assert.False(result.CanRefine);
            Assert.False(result.CanResume);
            Assert.Null(result.Round);
            Assert.NotNull(result.Snapshot);
            Assert.Equal(644, result.Snapshot!.SourceCatalogSize);
            Assert.Equal(2, result.Snapshot.Rows.Count);
            Assert.Equal("戌孝", result.Snapshot.Rows[0].Name);
            Assert.Contains("643", result.Message);
        });

        runner.Add("HeartpickCompat.V1Export_NewCharacterWithoutLegacyIndex_IsRejected", () =>
        {
            var catalog = BuildTestV1Catalog643(includeNewFutureCharacter: true);
            var round = HeartpickEngine.CreateRound(
                HeartpickRoundType.Custom,
                ["moritaka", "goblin:fire", "future_new_char"],
                seed: 777);
            var q0 = HeartpickEngine.GetCurrentQuestion(round, out _);
            round = HeartpickEngine.ApplyAnswer(round, q0, HeartpickLogKind.Best, bestId: q0[0]);
            round.Finished = true;

            bool exported = HeartpickRoundCodec.TryExportV1(
                round, catalog, out string json, out string? errorCode, out var unmappable);

            Assert.False(exported);
            Assert.Equal(string.Empty, json);
            Assert.Equal(HeartpickCodecErrors.UnmappableNewCharacters, errorCode);
            Assert.Equal(1, unmappable.Count);
            Assert.Equal("future_new_char", unmappable[0]);
        });

        runner.Add("HeartpickCompat.V1NoForecast_StandingsRefineAndDraftPrefixReplay_MatchOriginal", () =>
        {
            var catalog = BuildTestV1Catalog643();
            var pool = Enumerable.Range(0, 16).Select(i => catalog.ByLegacyV1Index[i].StableId).ToList();

            // Run a live top/policy=2 quick draft halfway (12 steps > 2*ceil(16/4)=8, so sharpness/focus are active!)
            var liveDraft = HeartpickEngine.CreateRound(HeartpickRoundType.Quick, pool, seed: 88888);
            var schedule = HeartpickEngine.Schedule(liveDraft);
            for (int q = 0; q < 12; q++)
            {
                var question = HeartpickEngine.GetCurrentQuestion(liveDraft, out var model, schedule);
                var kind = q == 5 ? HeartpickLogKind.Tie : HeartpickLogKind.Best;
                var best = kind == HeartpickLogKind.Best ? question[0] : null;
                var feeling = q == 5 ? HeartpickFeeling.Like : (HeartpickFeeling?)null;
                liveDraft = HeartpickEngine.ApplyAnswer(liveDraft, question, kind, best, feeling, precomputedModel: model);
            }

            Assert.False(liveDraft.Finished);
            Assert.True(liveDraft.Log.All(static e => e.Forecast is not null), "Live draft must carry forecast vectors.");

            var liveStandings = HeartpickEngine.Standings(liveDraft, catalog);
            double liveSharpness = HeartpickEngine.Sharpness(liveDraft.Log);
            var liveNextQuestion = HeartpickEngine.GetCurrentQuestion(liveDraft, out _, schedule);
            var liveRefineRound = HeartpickEngine.CreateRefineRound(liveDraft, catalog, liveStandings);
            var liveRefinePair = HeartpickEngine.GetCurrentQuestion(liveRefineRound, out _);

            // Export as v1 (which strips forecast from every log entry)
            Assert.True(HeartpickRoundCodec.TryExportV1(liveDraft, catalog, out string v1DraftJson, out var err));
            Assert.Null(err);
            Assert.False(v1DraftJson.Contains("\"forecast\"", StringComparison.Ordinal), "v1 export must strip forecast.");

            // Import back as unfinished v1 draft -> must automatically replay missing forecasts
            var imported = HeartpickRoundCodec.ImportV1(v1DraftJson, catalog);
            Assert.Equal(HeartpickImportMode.FullEditable, imported.Mode);
            Assert.True(imported.CanResume);
            Assert.True(imported.ForecastsReplayed);
            Assert.NotNull(imported.Round);

            var replayedDraft = imported.Round!;
            Assert.Equal(liveDraft.Log.Count, replayedDraft.Log.Count);
            for (int k = 0; k < liveDraft.Log.Count; k++)
            {
                var f1 = liveDraft.Log[k].Forecast!;
                var f2 = replayedDraft.Log[k].Forecast!;
                Assert.Equal(f1.Count, f2.Count);
                for (int j = 0; j < f1.Count; j++)
                    Assert.True(Math.Abs(f1[j] - f2[j]) < 1e-12, $"Replayed forecast mismatch at log[{k}][{j}]");
            }

            // Sharpness, next Focus question, standings, and refine pair must match 100%
            Assert.True(Math.Abs(liveSharpness - HeartpickEngine.Sharpness(replayedDraft.Log)) < 1e-12);
            var replayedNextQuestion = HeartpickEngine.GetCurrentQuestion(replayedDraft, out _, schedule);
            Assert.Equal(liveNextQuestion.Count, replayedNextQuestion.Count);
            for (int i = 0; i < liveNextQuestion.Count; i++)
                Assert.Equal(liveNextQuestion[i], replayedNextQuestion[i]);

            var replayedStandings = HeartpickEngine.Standings(replayedDraft, catalog);
            Assert.Equal(liveStandings.Count, replayedStandings.Count);
            for (int i = 0; i < liveStandings.Count; i++)
            {
                Assert.Equal(liveStandings[i].StableId, replayedStandings[i].StableId);
                Assert.Equal(liveStandings[i].Rank, replayedStandings[i].Rank);
                Assert.True(Math.Abs((liveStandings[i].Score ?? 0) - (replayedStandings[i].Score ?? 0)) < 1e-12);
                Assert.Equal(liveStandings[i].Range, replayedStandings[i].Range);
            }

            var replayedRefine = HeartpickEngine.CreateRefineRound(replayedDraft, catalog, replayedStandings);
            var replayedRefinePair = HeartpickEngine.GetCurrentQuestion(replayedRefine, out _);
            Assert.Equal(liveRefinePair.Count, replayedRefinePair.Count);
            for (int i = 0; i < liveRefinePair.Count; i++)
                Assert.Equal(liveRefinePair[i], replayedRefinePair[i]);
        });

        runner.Add("HeartpickCompat.V2NativeAndToolStateStore_RoundTripPreservesForecastDraftResult", () =>
        {
            var catalog = BuildTestV1Catalog643();
            var pool = new[] { "moritaka", "shirou", "goblin:fire", "mermaid:dark", "legacy_v1:309" };

            var draft = HeartpickEngine.CreateRound(HeartpickRoundType.Quick, pool, seed: 55555, catalog.CatalogRevision);
            var q0 = HeartpickEngine.GetCurrentQuestion(draft, out _);
            draft = HeartpickEngine.ApplyAnswer(draft, q0, HeartpickLogKind.Best, bestId: q0[0]);

            var finished = draft.Clone();
            finished.Finished = true;

            var state = new HeartpickToolState
            {
                CatalogRevision = catalog.CatalogRevision,
                Draft = draft,
                Result = finished
            };

            string v2Json = HeartpickRoundCodec.ExportV2(state);
            Assert.Contains("\"heartpick-haa-v2\"", v2Json);
            Assert.Contains("\"schemaVersion\": 2", v2Json);
            Assert.Contains("\"forecast\"", v2Json);

            var imported = HeartpickRoundCodec.ImportAuto(v2Json, catalog);
            Assert.Equal(HeartpickImportMode.FullEditable, imported.Mode);
            Assert.Equal(HeartpickFormat.V2, imported.SourceFormat);
            Assert.NotNull(imported.ToolState);
            Assert.NotNull(imported.ToolState!.Draft);
            Assert.NotNull(imported.ToolState.Result);
            Assert.Equal(1, imported.UnmappedLegacyCount);
            Assert.NotNull(imported.ToolState.Draft!.Log[0].Forecast);

            // Persist via JsonToolStateStore (config/tools/heartpick.json)
            var tempDir = Path.Combine(Path.GetTempPath(), $"haa-hp-store-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                var store = new JsonToolStateStore(tempDir);
                store.Save(HeartpickFormat.ToolId, state);
                var loaded = store.Load(HeartpickFormat.ToolId, static () => new HeartpickToolState());
                Assert.Equal(HeartpickFormat.V2, loaded.Format);
                Assert.Equal(HeartpickFormat.V2SchemaVersion, loaded.SchemaVersion);
                Assert.Equal(catalog.CatalogRevision, loaded.CatalogRevision);
                Assert.NotNull(loaded.Draft);
                Assert.NotNull(loaded.Result);
                Assert.Equal("goblin:fire", loaded.Draft!.Pool[2]);
                Assert.Equal("mermaid:dark", loaded.Draft.Pool[3]);
                Assert.Equal("legacy_v1:309", loaded.Draft.Pool[4]);
                Assert.NotNull(loaded.Draft.Log[0].Forecast);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
        });

        runner.Add("HeartpickCompat.LiveSidecarCatalog_LoadEnrichAndV1RoundTrip", () =>
        {
            var repoRoot = ResolveRepoRoot();
            var assetsDir = Path.Combine(repoRoot, "assets");
            var sidecarPath = Path.Combine(assetsDir, "data", "tools", "heartpick_catalog.json");
            Assert.True(File.Exists(sidecarPath), $"Expected sidecar catalog at '{sidecarPath}'.");

            var formation = Haa.Core.Formation.FormationCatalog.Load(repoRoot);
            var catalog = HeartpickCatalog.Load(assetsDir, formation);

            Assert.False(catalog.IsDegraded, $"Catalog load degraded: {catalog.LoadWarning}");
            Assert.Equal(643, catalog.Entries.Count);
            Assert.Equal(287, catalog.NamedEntries.Count);
            Assert.Equal(643, catalog.ByStableId.Count);
            Assert.Equal(643, catalog.ByLegacyV1Index.Count);

            int matchedWithIcon = catalog.Entries.Count(static e => !e.IsLegacyUnmapped && e.HasLocalIcon);
            int unmappedCount = catalog.Entries.Count(static e => e.IsLegacyUnmapped);
            Assert.Equal(558, matchedWithIcon);
            Assert.Equal(85, unmappedCount);

            Assert.True(catalog.TryGetByLegacyV1Index(317, out var e317));
            Assert.Equal("goblin:fire", e317!.StableId);
            Assert.Equal("哥布林（火）", e317.DisplayName);
            Assert.True(e317.HasLocalIcon);

            Assert.True(catalog.TryGetByLegacyV1Index(346, out var e346));
            Assert.Equal("mermaid:dark", e346!.StableId);
            Assert.Equal("美人鱼（冥）", e346.DisplayName);
            Assert.True(e346.HasLocalIcon);

            // Real v1 import/export round-trip against live sidecar including matched + unmapped items
            var quickPool = catalog.BuildQuickPool(stars: null, seed: 20261221);
            Assert.Equal(50, quickPool.Count);
            Assert.Equal(50, quickPool.Distinct(StringComparer.Ordinal).Count());

            var round = HeartpickEngine.CreateRound(
                HeartpickRoundType.Custom,
                ["moritaka", "goblin:fire", "mermaid:dark", "legacy_v1:309"],
                seed: 9102);
            for (int i = 0; i < 3; i++)
            {
                var q = HeartpickEngine.GetCurrentQuestion(round, out var m);
                round = HeartpickEngine.ApplyAnswer(round, q, HeartpickLogKind.Best, bestId: q[0], precomputedModel: m);
            }
            round = HeartpickEngine.FinishEarly(round);

            Assert.True(HeartpickRoundCodec.TryExportV1(round, catalog, out string v1Json, out var err), $"TryExportV1 failed: {err}");
            var reimported = HeartpickRoundCodec.ImportV1(v1Json, catalog);
            Assert.Equal(HeartpickImportMode.FullEditable, reimported.Mode);
            Assert.Equal(1, reimported.UnmappedLegacyCount);
            Assert.Equal("goblin:fire", reimported.Round!.Pool[1]);
            Assert.Equal("mermaid:dark", reimported.Round.Pool[2]);
            Assert.Equal("legacy_v1:309", reimported.Round.Pool[3]);
        });
    }

    private static string ResolveRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "assets", "data", "tools", "heartpick_catalog.json")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return Directory.GetCurrentDirectory();
    }

    private static HeartpickCatalog BuildTestV1Catalog643(bool includeNewFutureCharacter = false)
    {
        var entries = new List<HeartpickCharacterEntry>(HeartpickFormat.LegacyV1CatalogSize + 1);
        for (int i = 0; i < HeartpickFormat.LegacyV1CatalogSize; i++)
        {
            HeartpickCharacterEntry entry = i switch
            {
                0 => new HeartpickCharacterEntry("moritaka", 0, "named", "moritaka", true, true, "Moritaka", "戌孝", "犬塚モリタカ", ["森高"], ["summoners"], ["shinjuku"], [new(3, "water", "slash"), new(5, "fire", "slash")]),
                1 => new HeartpickCharacterEntry("shirou", 1, "named", "shirou", true, true, "Shiro", "志郎", "本居シロウ", ["志朗"], ["summoners"], ["shinjuku"], [new(3, "dark", "magic"), new(5, "light", "magic")]),
                309 => new HeartpickCharacterEntry("legacy_v1:309", 309, "no_cards", null, false, false, "Wyrm", "", "", [], ["game_masters"], ["bukuro"], []),
                317 => new HeartpickCharacterEntry("goblin:fire", 317, "other_cards", "goblin:fire", false, true, "Red Oni", "哥布林（火）", "", [], ["summoners"], ["no_school"], [new(2, "fire", "thrust")]),
                346 => new HeartpickCharacterEntry("mermaid:dark", 346, "other_cards", "mermaid:dark", false, true, "Nether Mermaid", "美人鱼（冥）", "", [], ["summoners"], ["no_school"], [new(2, "dark", "magic")]),
                563 => new HeartpickCharacterEntry("legacy_v1:563", 563, "other_cards", null, false, true, "Red Ghost", "", "", [], ["summoners"], ["no_school"], [new(1, "", "")]),
                605 => new HeartpickCharacterEntry("legacy_v1:605", 605, "no_cards", null, false, false, "Lil' Salomon", "", "", [], ["summoners"], ["shinjuku"], []),
                642 => new HeartpickCharacterEntry("legacy_v1:642", 642, "other_cards", null, false, false, "Nether Lucky Cat", "", "", [], ["summoners"], ["no_school"], [new(1, "", "")]),
                _ => i >= 558
                    ? new HeartpickCharacterEntry($"legacy_v1:{i}", i, "no_cards", null, false, false, $"Legacy {i}", "", "", [], ["no_guild"], ["no_school"], [])
                    : new HeartpickCharacterEntry($"char_{i:D3}", i, i < 287 ? "named" : "other_cards", $"char_{i:D3}", i < 287, true, $"Char {i}", $"角色{i}", "", [], ["summoners"], ["shinjuku"], [new(4, "fire", "slash")])
            };
            entries.Add(entry);
        }

        if (includeNewFutureCharacter)
        {
            entries.Add(new HeartpickCharacterEntry(
                StableId: "future_new_char",
                LegacyV1Index: null,
                Group: "named",
                HaaKey: "future_new_char",
                Named: true,
                Base: true,
                Name: "Future New Character",
                Cn: "未来新角色",
                Jp: "",
                Aliases: [],
                Guilds: ["summoners"],
                Schools: ["shinjuku"],
                Cards: [new HeartpickCardVariant(5, "world", "magic")]));
        }

        return HeartpickCatalog.FromEntries(entries, HeartpickFormat.DefaultCatalogRevision, HeartpickFormat.LegacyV1CatalogSize);
    }
}

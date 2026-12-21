using System.Diagnostics;
using Haa.Core.Config;
using Haa.Core.Tools.Heartpick;

namespace Haa.Core.Tests;

public static class HeartpickEngineTests
{
    private const double GoldenTolerance = 1e-6;

    public static void Register(TestRunner runner)
    {
        ArgumentNullException.ThrowIfNull(runner);

        runner.Add("HeartpickEngine.Golden_PoolSize2_CustomPairwise", () =>
            AssertGoldenCase(
                n: 2, seed: 12345, type: HeartpickRoundType.Custom, mode: HeartpickMode.Full, policy: 1,
                steps: 1, expectedLargePool: false,
                expectedSharpness: 1.0,
                expectedOrder: [0, 1],
                expectedScores: [0.35155446947991126, -0.35155446947991115],
                expectedHits: [0.763671875, 0.236328125],
                expectedFirst: [0.763671875, 0.236328125],
                expectedBands: [(1, 2), (1, 2)],
                expectedMiss: 0.236328125,
                expectedNextQ: [1, 0],
                expectedRefQ: [1, 0],
                expectedFirstRound: [1, 0],
                expectedLastRound: [1, 0]));

        runner.Add("HeartpickEngine.Golden_PoolSize4_CustomPairwise", () =>
            AssertGoldenCase(
                n: 4, seed: 23456, type: HeartpickRoundType.Custom, mode: HeartpickMode.Full, policy: 1,
                steps: 6, expectedLargePool: false,
                expectedSharpness: 1.0,
                expectedOrder: [0, 2, 1, 3],
                expectedScores: [0.3186823586636233, 0.16450726837615454, 0.049089032714551034, -0.7056201882374168],
                expectedHits: [0.7265625, 0.623046875, 0.56640625, 0.083984375],
                expectedFirst: [0.423828125, 0.296875, 0.248046875, 0.03125],
                expectedBands: [(1, 3), (1, 4), (1, 4), (3, 4)],
                expectedMiss: 0.650390625,
                expectedNextQ: [3, 0],
                expectedRefQ: [2, 0],
                expectedFirstRound: [3, 0],
                expectedLastRound: [2, 1]));

        runner.Add("HeartpickEngine.Golden_PoolSize5_QuickTopFocus", () =>
            AssertGoldenCase(
                n: 5, seed: 34567, type: HeartpickRoundType.Quick, mode: HeartpickMode.Top, policy: 2,
                steps: 14, expectedLargePool: false,
                expectedSharpness: 0.9440839945823589,
                expectedOrder: [0, 1, 2, 3, 4],
                expectedScores: [0.5433930867167804, 0.15449707120831607, 0.06767526778077715, -0.1331575788882826, -0.7588726116591591],
                expectedHits: [1.0, 1.0, 1.0, 1.0, 1.0],
                expectedFirst: [0.693359375, 0.099609375, 0.146484375, 0.05078125, 0.009765625],
                expectedBands: [(1, 3), (2, 4), (1, 4), (2, 5), (4, 5)],
                expectedMiss: 0.0,
                expectedNextQ: [0, 2],
                expectedRefQ: [2, 4],
                expectedFirstRound: [1, 4, 0],
                expectedLastRound: [0, 3, 1]));

        runner.Add("HeartpickEngine.Golden_PoolSize50_QuickTop", () =>
            AssertGoldenCase(
                n: 50, seed: 45678, type: HeartpickRoundType.Quick, mode: HeartpickMode.Top, policy: 2,
                steps: 36, expectedLargePool: false,
                expectedSharpness: 0.9177500505128965,
                expectedOrder: [10, 4, 7, 5, 11, 12, 2, 16],
                expectedScores: [0.9213946730307656, 0.8908575381557562, 0.6809124484507523, 0.6506739415059616, 0.5441378122106098, 0.5091566937791155, 0.38576505098480723, 0.2802791020248038],
                expectedHits: [0.517578125, 0.44140625, 0.2890625, 0.291015625, 0.25, 0.201171875, 0.181640625, 0.099609375],
                expectedFirst: [0.1484375, 0.109375, 0.041015625, 0.078125, 0.03515625, 0.029296875, 0.05078125, 0.005859375],
                expectedBands: [(1, 18), (1, 18), (2, 23), (2, 25), (3, 27), (3, 26), (3, 32), (6, 34)],
                expectedMiss: 3.2109375,
                expectedNextQ: [4, 36],
                expectedRefQ: [9, 6],
                expectedFirstRound: [38, 27, 30, 26],
                expectedLastRound: [32, 31, 7, 37]));

        runner.Add("HeartpickEngine.Golden_PoolSize104_FullHessianBoundary", () =>
            AssertGoldenCase(
                n: 104, seed: 56789, type: HeartpickRoundType.Quick, mode: HeartpickMode.Top, policy: 2,
                steps: 60, expectedLargePool: false,
                expectedSharpness: 0.9753274128948969,
                expectedOrder: [8, 1, 11, 25, 5, 62, 4, 10],
                expectedScores: [1.2863387025409563, 1.0995695409953397, 1.0032152806064587, 0.8359464511729525, 0.7548733405709778, 0.749626092994227, 0.6259998128560531, 0.6012580579180127],
                expectedHits: [0.482421875, 0.302734375, 0.244140625, 0.232421875, 0.154296875, 0.169921875, 0.123046875, 0.08203125],
                expectedFirst: [0.166015625, 0.06640625, 0.0390625, 0.064453125, 0.052734375, 0.033203125, 0.017578125, 0.01171875],
                expectedBands: [(1, 28), (2, 29), (3, 33), (2, 51), (3, 57), (3, 54), (4, 60), (6, 58)],
                expectedMiss: 3.583984375,
                expectedNextQ: [8, 5],
                expectedRefQ: [17, 2],
                expectedFirstRound: [36, 17, 63, 98],
                expectedLastRound: [80, 38, 86, 6]));

        runner.Add("HeartpickEngine.Golden_PoolSize105_DiagonalApproximationBoundary", () =>
            AssertGoldenCase(
                n: 105, seed: 67890, type: HeartpickRoundType.Quick, mode: HeartpickMode.Top, policy: 2,
                steps: 60, expectedLargePool: true,
                expectedSharpness: 0.9696414611558523,
                expectedOrder: [3, 36, 11, 20, 1, 10, 18, 0],
                expectedScores: [1.057325344260703, 1.0201636280812831, 1.0039915280198124, 0.9995343340907143, 0.7791592504388233, 0.7590774955346625, 0.7560070633551298, 0.6847627697425792],
                expectedHits: [0.265625, 0.328125, 0.3671875, 0.2734375, 0.1953125, 0.15625, 0.234375, 0.15625],
                expectedFirst: [0.0625, 0.1328125, 0.1171875, 0.046875, 0.046875, 0.03125, 0.03125, 0.0234375],
                expectedBands: [(2, 32), (1, 38), (1, 36), (3, 42), (3, 43), (4, 53), (2, 48), (4, 56)],
                expectedMiss: 3.5703125,
                expectedNextQ: [80, 36],
                expectedRefQ: [17, 8],
                expectedFirstRound: [89, 32, 98, 24],
                expectedLastRound: [8, 63, 27, 19]));

        runner.Add("HeartpickEngine.Golden_PoolSize287_FullAndBenchmark", () =>
        {
            var state = AssertGoldenCase(
                n: 287, seed: 78901, type: HeartpickRoundType.Full, mode: HeartpickMode.Full, policy: 1,
                steps: 155, expectedLargePool: true,
                expectedSharpness: 1.0,
                expectedOrder: [7, 20, 6, 54, 38, 1, 5, 64],
                expectedScores: [1.166178606714576, 1.1352466997888644, 1.108842902996182, 1.106390496237084, 1.0539010205242951, 1.0035916019610382, 0.9967254097494784, 0.93302400028231],
                expectedHits: [0.2265625, 0.21875, 0.1484375, 0.21875, 0.1875, 0.1640625, 0.140625, 0.15625],
                expectedFirst: [0.046875, 0.078125, 0.0234375, 0.0625, 0.0390625, 0.0546875, 0.03125, 0.0390625],
                expectedBands: [(2, 81), (2, 91), (3, 107), (3, 113), (2, 93), (4, 85), (3, 102), (3, 112)],
                expectedMiss: 4.0,
                expectedNextQ: [264, 66],
                expectedRefQ: [16, 19],
                expectedFirstRound: [190, 1, 177, 105],
                expectedLastRound: [118, 44, 269, 135]);

            // Warmup & measure single Infer(287) and Standings(287) latency
            _ = HeartpickEngine.Infer(state);
            const int runs = 10;
            var swInfer = Stopwatch.StartNew();
            HeartpickInferenceModel? lastModel = null;
            for (int r = 0; r < runs; r++)
                lastModel = HeartpickEngine.Infer(state);
            swInfer.Stop();
            double avgInferMs = swInfer.Elapsed.TotalMilliseconds / runs;

            var swStandings = Stopwatch.StartNew();
            var rows = HeartpickEngine.Standings(state);
            swStandings.Stop();

            Assert.NotNull(lastModel);
            Assert.True(rows.Count > 0, "287-pool standings must be non-empty.");
            Assert.True(avgInferMs < 200.0, $"287-pool single Infer took {avgInferMs:F3} ms, unexpectedly slow.");
            Console.WriteLine($"    [BENCH] Pool=287 single Infer avg={avgInferMs:F3} ms (over {runs} runs), Standings(with Bands)={swStandings.Elapsed.TotalMilliseconds:F3} ms");
        });

        runner.Add("HeartpickEngine.Golden_PinWorstConfirmed_RoundsM8_Width4", () =>
        {
            var pool32 = BuildIds(32);
            var r32 = HeartpickEngine.Rounds(pool32, 1);
            AssertSequenceEqual(["c031", "c013", "c006", "c016"], r32[8]);
            AssertSequenceEqual(["c007", "c021", "c024", "c014"], r32[9]);

            var pool12 = BuildIds(12);
            var state = new HeartpickRoundRecord
            {
                Pool = [.. pool12],
                Seed = 99991,
                Mode = HeartpickMode.Top,
                Policy = 2,
                Type = HeartpickRoundType.Quick,
                Start = 0,
                End = 16,
                Finished = false,
                Pin = Id(3),
                Confirmed = [Id(5)],
                Log =
                [
                    new() { Ids = [Id(0), Id(1), Id(2), Id(3)], Kind = HeartpickLogKind.Best, Best = Id(0), Worst = Id(3), Duel = false },
                    new() { Ids = [Id(4), Id(5), Id(6), Id(7)], Kind = HeartpickLogKind.Best, Best = Id(4), Worst = Id(7), Duel = false },
                    new() { Ids = [Id(8), Id(9), Id(10), Id(11)], Kind = HeartpickLogKind.Tie, Feeling = HeartpickFeeling.Like, Duel = false },
                    new() { Ids = [Id(0), Id(4), Id(8), Id(2)], Kind = HeartpickLogKind.Best, Best = Id(0), Worst = Id(8), Duel = false },
                    new() { Ids = [Id(1), Id(5), Id(9), Id(6)], Kind = HeartpickLogKind.Tie, Feeling = HeartpickFeeling.Indifferent, Duel = false },
                    new() { Ids = [Id(3), Id(7), Id(10), Id(11)], Kind = HeartpickLogKind.Tie, Duel = false },
                    new() { Ids = [Id(0), Id(1)], Kind = HeartpickLogKind.Best, Best = Id(0), Duel = true },
                    new() { Ids = [Id(4), Id(2)], Kind = HeartpickLogKind.Best, Best = Id(4), Duel = true }
                ]
            };

            var replayed = HeartpickEngine.ReplayMissingForecasts(state, out int replayedCount);
            Assert.Equal(8, replayedCount);
            AssertNear(0.0, replayed.Log[^1].Forecast![0], GoldenTolerance);
            AssertNear(-0.8292473262665514, replayed.Log[^1].Forecast![1], GoldenTolerance);

            var inf = HeartpickEngine.Infer(replayed);
            double[] expectedScores =
            [
                1.1685711843506006, -0.023735919226093253, 0.1191695571929346, -0.5296197036105916,
                0.7042574619565193, -0.06893160528476924, -0.06893160528476924, -0.5777837906579107,
                -0.3420594296774636, -0.050939128142198455, -0.11322529540508659, -0.11322529540508659
            ];
            for (int i = 0; i < expectedScores.Length; i++)
                AssertNear(expectedScores[i], inf.Scores[i], GoldenTolerance, $"score[{i}]");

            var sl = HeartpickEngine.Shortlist(replayed, inf);
            int[] expectedSlOrder = [3, 0, 4, 2, 1, 9, 5, 6, 10, 11, 8, 7];
            double[] expectedSlHits =
            [
                0.9453125, 0.275390625, 0.400390625, 1.0, 0.830078125, 0.29296875,
                0.2265625, 0.05859375, 0.171875, 0.28515625, 0.25, 0.263671875
            ];
            AssertSequenceEqual(expectedSlOrder, sl.Order);
            for (int i = 0; i < expectedSlHits.Length; i++)
                AssertNear(expectedSlHits[i], sl.Hits[i], GoldenTolerance, $"sl.Hits[{i}]");
            AssertNear(1.548828125, sl.Miss, GoldenTolerance);

            var focus4 = HeartpickEngine.Select(replayed, inf, 4);
            AssertSequenceEqual([Id(11), Id(10), Id(1), Id(5)], focus4);

            var fullCopy = replayed.Clone();
            fullCopy.Mode = HeartpickMode.Full;
            fullCopy.Policy = 1;
            var selectFull4 = HeartpickEngine.Select(fullCopy, inf, 4);
            AssertSequenceEqual([Id(10), Id(11), Id(6), Id(5)], selectFull4);

            // Standings priority: Pin(3) first, Confirmed(5) second, then score descending
            var rows = HeartpickEngine.Standings(replayed);
            Assert.Equal(Id(3), rows[0].StableId);
            Assert.Equal(1, rows[0].Rank);
            Assert.Equal(Id(5), rows[1].StableId);
            Assert.Equal(2, rows[1].Rank);
            Assert.Equal(Id(0), rows[2].StableId);
            Assert.Equal(3, rows[2].Rank);
        });

        runner.Add("HeartpickEngine.AllActions_PickLikeTieIndifferentSkipUndoRefine", () =>
        {
            var pool = BuildIds(8);
            var round = HeartpickEngine.CreateRound(HeartpickRoundType.Quick, pool, seed: 424242);
            var schedule = HeartpickEngine.Schedule(round);

            var q0 = HeartpickEngine.GetCurrentQuestion(round, out var m0, schedule);
            Assert.Null(m0);
            round = HeartpickEngine.ApplyAnswer(round, q0, HeartpickLogKind.Best, bestId: q0[0]);
            Assert.Equal(1, round.Log.Count);
            Assert.NotNull(round.Log[0].Forecast);

            var q1 = HeartpickEngine.GetCurrentQuestion(round, out _, schedule);
            round = HeartpickEngine.ApplyAnswer(round, q1, HeartpickLogKind.Tie, feeling: HeartpickFeeling.Like);
            Assert.Equal(HeartpickFeeling.Like, round.Log[1].Feeling);

            var q2 = HeartpickEngine.GetCurrentQuestion(round, out _, schedule);
            round = HeartpickEngine.ApplyAnswer(round, q2, HeartpickLogKind.Tie);
            Assert.Null(round.Log[2].Feeling);

            var q3 = HeartpickEngine.GetCurrentQuestion(round, out _, schedule);
            round = HeartpickEngine.ApplyAnswer(round, q3, HeartpickLogKind.Tie, feeling: HeartpickFeeling.Indifferent);
            Assert.Equal(HeartpickFeeling.Indifferent, round.Log[3].Feeling);

            // Undo removes last entry without losing earlier entries
            var afterUndo = HeartpickEngine.UndoLastAnswer(round);
            Assert.Equal(3, afterUndo.Log.Count);
            Assert.Equal(4, round.Log.Count); // original unmodified

            // Skip does not contribute to scores
            var q4 = HeartpickEngine.GetCurrentQuestion(afterUndo, out _, schedule);
            var withSkip = HeartpickEngine.ApplyAnswer(afterUndo, q4, HeartpickLogKind.Skip);
            Assert.Equal(HeartpickLogKind.Skip, withSkip.Log[^1].Kind);

            // Finish early and start refine round
            var finished = HeartpickEngine.FinishEarly(withSkip);
            Assert.True(finished.Finished);
            var refine = HeartpickEngine.CreateRefineRound(finished);
            Assert.Equal(HeartpickRoundType.Refine, refine.Type);
            Assert.NotNull(refine.Refine);
            Assert.False(refine.Finished);

            var refQ = HeartpickEngine.GetCurrentQuestion(refine, out var refModel);
            Assert.NotNull(refModel);
            Assert.Equal(2, refQ.Count);

            var afterRefPick = HeartpickEngine.ApplyAnswer(refine, refQ, HeartpickLogKind.Best, bestId: refQ[0], precomputedModel: refModel);
            Assert.True(afterRefPick.Log[^1].Refine == true);
            Assert.Null(afterRefPick.Log[^1].Forecast); // refine entries do not record forecast
            Assert.True(afterRefPick.Log[^1].Duel);

            // Undo inside refine stops at refine.Start
            var undoneRefine = HeartpickEngine.UndoLastAnswer(afterRefPick);
            Assert.Equal(refine.Start, undoneRefine.Log.Count);
            var undoneAgain = HeartpickEngine.UndoLastAnswer(undoneRefine);
            Assert.Equal(refine.Start, undoneAgain.Log.Count);
        });

        runner.Add("HeartpickEngine.CausalPerturbation_1_ExportInvariance", () =>
        {
            var catalog = BuildSyntheticCatalog(16);
            var pool = Enumerable.Range(0, 12).Select(i => catalog.ByLegacyV1Index[i].StableId).ToList();
            var round = SimulateRoundWithStableIds(pool, seed: 8001, HeartpickRoundType.Quick, HeartpickMode.Top, policy: 2, steps: 10);
            round.Finished = true;

            string snapshotBefore = HeartpickRoundCodec.ExportV2Round(round);
            var standingsBefore = HeartpickEngine.Standings(round, catalog);

            string v2Json = HeartpickRoundCodec.ExportV2(new HeartpickToolState { Result = round });
            bool v1Ok = HeartpickRoundCodec.TryExportV1(round, catalog, out string v1Json, out var err);
            Assert.True(v1Ok, $"TryExportV1 failed: {err}");
            Assert.True(v2Json.Length > 0 && v1Json.Length > 0);

            string snapshotAfter = HeartpickRoundCodec.ExportV2Round(round);
            var standingsAfter = HeartpickEngine.Standings(round, catalog);

            Assert.Equal(snapshotBefore, snapshotAfter);
            Assert.Equal(standingsBefore.Count, standingsAfter.Count);
            for (int i = 0; i < standingsBefore.Count; i++)
            {
                Assert.Equal(standingsBefore[i].StableId, standingsAfter[i].StableId);
                Assert.Equal(standingsBefore[i].Rank, standingsAfter[i].Rank);
                Assert.Equal(standingsBefore[i].Score, standingsAfter[i].Score);
                Assert.Equal(standingsBefore[i].Range, standingsAfter[i].Range);
            }
        });

        runner.Add("HeartpickEngine.CausalPerturbation_2_SelectionDoesNotMutateLog", () =>
        {
            var pool = BuildIds(16);
            var state = SimulateRoundWithStableIds(pool, seed: 8002, HeartpickRoundType.Quick, HeartpickMode.Top, policy: 2, steps: 10);
            int logCountBefore = state.Log.Count;
            string serializedBefore = HeartpickRoundCodec.ExportV2Round(state);

            var sched = HeartpickEngine.Schedule(state);
            var m = HeartpickEngine.Infer(state);
            var q1 = HeartpickEngine.GetCurrentQuestion(state, out _, sched);
            var q2 = HeartpickEngine.Select(state, m, 2);
            var q3 = HeartpickEngine.Focus(state, m, 4);
            var q4 = HeartpickEngine.Next(state, m, null, duel: true);
            var refState = HeartpickEngine.CreateRefineRound(state);
            var q5 = HeartpickEngine.RefinePair(refState, m);

            Assert.Equal(logCountBefore, state.Log.Count);
            Assert.Equal(serializedBefore, HeartpickRoundCodec.ExportV2Round(state));

            // Deterministic replay produces identical selection
            var q1Again = HeartpickEngine.GetCurrentQuestion(state, out _, sched);
            var q2Again = HeartpickEngine.Select(state, m, 2);
            var q3Again = HeartpickEngine.Focus(state, m, 4);
            var q4Again = HeartpickEngine.Next(state, m, null, duel: true);
            var q5Again = HeartpickEngine.RefinePair(refState, m);
            AssertSequenceEqual(q1, q1Again);
            AssertSequenceEqual(q2, q2Again);
            AssertSequenceEqual(q3, q3Again);
            AssertSequenceEqual(q4, q4Again);
            AssertSequenceEqual(q5, q5Again);
        });

        runner.Add("HeartpickEngine.CausalPerturbation_3_ScoringDoesNotMutateAnswersOrPool", () =>
        {
            var pool = BuildIds(18);
            var state = SimulateRoundWithStableIds(pool, seed: 8003, HeartpickRoundType.Quick, HeartpickMode.Top, policy: 2, steps: 12);
            // Strip forecasts on original to ensure ReplayMissingForecasts doesn't mutate input either
            foreach (var e in state.Log)
                e.Forecast = null;

            var poolCopy = state.Pool.ToArray();
            string beforeJson = HeartpickRoundCodec.ExportV2Round(state);

            var m = HeartpickEngine.Infer(state);
            _ = m.Hits;
            _ = m.First;
            _ = m.Bands;
            _ = HeartpickEngine.Shortlist(state, m);
            _ = HeartpickEngine.Forecast(state, m, [pool[0], pool[1]]);
            _ = HeartpickEngine.Sharpness(state.Log);
            _ = HeartpickEngine.Standings(state);
            var replayed = HeartpickEngine.ReplayMissingForecasts(state, out int count);

            Assert.True(count > 0);
            AssertSequenceEqual(poolCopy, state.Pool);
            Assert.Equal(beforeJson, HeartpickRoundCodec.ExportV2Round(state));
            Assert.True(state.Log.All(static e => e.Forecast is null), "Original log entries must remain unmodified.");
            Assert.True(replayed.Log.Any(static e => e.Forecast is not null), "Replayed copy must contain reconstructed forecasts.");
        });

        runner.Add("HeartpickEngine.CausalPerturbation_4_CorruptInputZeroPollution", () =>
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"haa-hp-test-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                // Corrupt sidecar file degrades safely without throwing
                var badCatalogPath = Path.Combine(tempDir, "bad_catalog.json");
                File.WriteAllText(badCatalogPath, "{not valid json!!!");
                var degraded = HeartpickCatalog.LoadFromFile(badCatalogPath);
                Assert.True(degraded.IsDegraded);
                Assert.Equal(0, degraded.Entries.Count);

                // Missing directory degrades safely without throwing
                var missing = HeartpickCatalog.Load(Path.Combine(tempDir, "nonexistent"));
                Assert.True(missing.IsDegraded);

                // Valid state in IToolStateStore survives failed/corrupt import attempts untouched
                var store = new JsonToolStateStore(tempDir);
                var catalog = BuildSyntheticCatalog(16);
                var validRound = SimulateRoundWithStableIds(
                    Enumerable.Range(0, 6).Select(i => catalog.ByLegacyV1Index[i].StableId).ToList(),
                    seed: 8004, HeartpickRoundType.Quick, HeartpickMode.Top, policy: 2, steps: 6);
                validRound.Finished = true;
                var toolState = new HeartpickToolState { Result = validRound };
                store.Save(HeartpickFormat.ToolId, toolState);

                string savedBefore = HeartpickRoundCodec.ExportV2(toolState);

                var badAuto1 = HeartpickRoundCodec.ImportAuto("{broken", catalog);
                var badAuto2 = HeartpickRoundCodec.ImportV1("{\"format\":\"heartpick-round-v1\",\"catalog\":999,\"pool\":[0,1],\"log\":[]}", catalog);
                var badAuto3 = HeartpickRoundCodec.ImportV2("{\"format\":\"heartpick-haa-v2\",\"schemaVersion\":2}", catalog);
                Assert.Equal(HeartpickImportMode.Invalid, badAuto1.Mode);
                Assert.Equal(HeartpickImportMode.ReadOnlySnapshot, badAuto2.Mode);
                Assert.Equal(HeartpickImportMode.Invalid, badAuto3.Mode);

                var reloaded = store.Load(HeartpickFormat.ToolId, static () => new HeartpickToolState());
                Assert.Equal(savedBefore, HeartpickRoundCodec.ExportV2(reloaded));
            }
            finally
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
        });

        runner.Add("HeartpickCatalog.FilterAndBuildQuickPool", () =>
        {
            var entries = new List<HeartpickCharacterEntry>();
            for (int i = 0; i < 65; i++)
            {
                int star = (i % 5) + 1;
                string elem = i % 2 == 0 ? "fire" : "water";
                string weapon = i % 3 == 0 ? "slash" : "magic";
                var cards = new List<HeartpickCardVariant> { new(star, elem, weapon) };
                if (i == 0)
                {
                    // Multi-variant character: has 5★ water magic AND 3★ fire slash (no single 5★ fire slash!)
                    cards =
                    [
                        new HeartpickCardVariant(5, "water", "magic"),
                        new HeartpickCardVariant(3, "fire", "slash")
                    ];
                }
                entries.Add(new HeartpickCharacterEntry(
                    StableId: $"hero_{i:D3}",
                    LegacyV1Index: i,
                    Group: i < 55 ? "named" : "other_cards",
                    HaaKey: $"hero_{i:D3}",
                    Named: i < 55,
                    Base: true,
                    Name: $"Hero {i}",
                    Cn: $"角色{i}",
                    Jp: $"キャラ{i}",
                    Aliases: [$"alias_{i}"],
                    Guilds: [i % 2 == 0 ? "summoners" : "tycoons"],
                    Schools: [i % 3 == 0 ? "shinjuku" : "roppongi"],
                    Cards: cards));
            }

            var catalog = HeartpickCatalog.FromEntries(entries, legacyV1CatalogSize: 643);

            // Same-variant card constraint: hero_000 has 5★ water magic + 3★ fire slash, must NOT match 5★ + fire + slash
            var strictCards = catalog.Filter(new HeartpickFilterCriteria
            {
                Stars = [5],
                Element = "fire",
                Weapon = "slash",
                Query = "alias_0"
            });
            Assert.False(strictCards.Any(e => e.StableId == "hero_000"), "Card constraints must hold on the same variant.");

            var matchingVariant = catalog.Filter(new HeartpickFilterCriteria
            {
                Stars = [3],
                Element = "fire",
                Weapon = "slash",
                Query = "キャラ0"
            });
            Assert.Equal(1, matchingVariant.Count);
            Assert.Equal("hero_000", matchingVariant[0].StableId);

            // History filter check
            var history = new HeartpickHistoryContext(
                new Dictionary<string, int>(StringComparer.Ordinal) { ["hero_001"] = 1, ["hero_007"] = 7 },
                new HashSet<string>(StringComparer.Ordinal) { "hero_001", "hero_007" });

            Assert.Equal(1, catalog.Filter(new HeartpickFilterCriteria { History = HeartpickHistoryFilter.Top5 }, history).Count);
            Assert.Equal(2, catalog.Filter(new HeartpickFilterCriteria { History = HeartpickHistoryFilter.Top10 }, history).Count);
            Assert.Equal(63, catalog.Filter(new HeartpickFilterCriteria { History = HeartpickHistoryFilter.Unseen }, history).Count);

            // BuildQuickPool caps at 50 and rotates unseen + priority
            var quickAll = catalog.BuildQuickPool(stars: null, seed: 12345);
            Assert.Equal(50, quickAll.Count);
            Assert.Equal(50, quickAll.Distinct(StringComparer.Ordinal).Count());

            var quickStars = catalog.BuildQuickPool(stars: [5, 1], seed: 12345);
            Assert.True(quickStars.Count > 0 && quickStars.Count <= 50);
            Assert.Equal(quickStars.Count, quickStars.Distinct(StringComparer.Ordinal).Count());
        });
    }

    private static HeartpickRoundRecord AssertGoldenCase(
        int n,
        int seed,
        HeartpickRoundType type,
        HeartpickMode mode,
        int policy,
        int steps,
        bool expectedLargePool,
        double expectedSharpness,
        int[] expectedOrder,
        double[] expectedScores,
        double[] expectedHits,
        double[] expectedFirst,
        (int Low, int High)[] expectedBands,
        double expectedMiss,
        int[] expectedNextQ,
        int[] expectedRefQ,
        int[] expectedFirstRound,
        int[] expectedLastRound)
    {
        var pool = BuildIds(n);
        var state = new HeartpickRoundRecord
        {
            Pool = [.. pool],
            Seed = seed,
            Mode = mode,
            Policy = policy,
            Type = type,
            Start = 0,
            End = n <= 4 ? n * (n - 1) / 2 : 2 * ((n + 3) / 4) + (type == HeartpickRoundType.Quick ? 10 : (n + 1) / 2),
            Finished = false
        };

        var queue = HeartpickEngine.Schedule(state);
        AssertSequenceEqual(expectedFirstRound.Select(Id).ToArray(), queue[0]);
        AssertSequenceEqual(expectedLastRound.Select(Id).ToArray(), queue[^1]);

        for (int q = 0; q < steps; q++)
        {
            IReadOnlyList<string>? scheduled = q < queue.Count ? queue[q] : null;
            HeartpickInferenceModel? model = scheduled is not null ? null : HeartpickEngine.Infer(state);
            var question = scheduled ?? HeartpickEngine.Next(state, model!, null, duel: true);

            HeartpickLogKind kind;
            string? best = null;
            HeartpickFeeling? feeling = null;

            if (q % 11 == 9 && q > 0)
            {
                kind = HeartpickLogKind.Skip;
            }
            else if (q % 7 == 3)
            {
                kind = HeartpickLogKind.Tie;
                feeling = HeartpickFeeling.Like;
            }
            else if (q % 7 == 5)
            {
                kind = HeartpickLogKind.Tie;
                feeling = HeartpickFeeling.Indifferent;
            }
            else if (q % 9 == 4)
            {
                kind = HeartpickLogKind.Tie;
            }
            else
            {
                kind = HeartpickLogKind.Best;
                best = question.OrderBy(static id => id, StringComparer.Ordinal).First();
            }

            state = HeartpickEngine.ApplyAnswer(state, question, kind, best, feeling, precomputedModel: model);
        }

        var inf = HeartpickEngine.Infer(state);
        Assert.Equal(expectedLargePool, inf.IsLargePool);
        if (expectedLargePool)
            Assert.Null(inf.Covariance);
        else
            Assert.NotNull(inf.Covariance);

        AssertNear(expectedSharpness, HeartpickEngine.Sharpness(state.Log), GoldenTolerance, $"n={n} sharpness");
        AssertNear(expectedMiss, inf.Miss, GoldenTolerance, $"n={n} miss");

        for (int k = 0; k < expectedOrder.Length; k++)
        {
            int idx = inf.Order[k];
            Assert.Equal(expectedOrder[k], idx, $"n={n} order[{k}]");
            AssertNear(expectedScores[k], inf.Scores[idx], GoldenTolerance, $"n={n} score[{k}]");
            AssertNear(expectedHits[k], inf.Hits[idx], GoldenTolerance, $"n={n} hits[{k}]");
            AssertNear(expectedFirst[k], inf.First[idx], GoldenTolerance, $"n={n} first[{k}]");
            Assert.Equal(expectedBands[k].Low, inf.Bands[idx].Low, $"n={n} bandLow[{k}]");
            Assert.Equal(expectedBands[k].High, inf.Bands[idx].High, $"n={n} bandHigh[{k}]");
        }

        var nextQ = HeartpickEngine.Next(state, inf, null, duel: true);
        AssertSequenceEqual(expectedNextQ.Select(Id).ToArray(), nextQ);

        var refState = state.Clone();
        refState.Refine = new HeartpickRefineState
        {
            Start = state.Log.Count,
            End = state.Log.Count + 4,
            Ids = pool.Take(Math.Min(n, 20)).ToList()
        };
        var refQ = HeartpickEngine.Next(refState, inf, null, duel: true);
        AssertSequenceEqual(expectedRefQ.Select(Id).ToArray(), refQ);

        return state;
    }

    private static HeartpickRoundRecord SimulateRoundWithStableIds(
        IReadOnlyList<string> pool,
        int seed,
        HeartpickRoundType type,
        HeartpickMode mode,
        int policy,
        int steps)
    {
        var state = HeartpickEngine.CreateRound(type, pool, seed);
        state.Mode = mode;
        state.Policy = policy;
        var queue = HeartpickEngine.Schedule(state);
        for (int q = 0; q < steps; q++)
        {
            var question = HeartpickEngine.GetCurrentQuestion(state, out var model, queue);
            state = HeartpickEngine.ApplyAnswer(state, question, HeartpickLogKind.Best, bestId: question[0], precomputedModel: model);
        }
        return state;
    }

    private static HeartpickCatalog BuildSyntheticCatalog(int count)
    {
        var entries = new List<HeartpickCharacterEntry>(HeartpickFormat.LegacyV1CatalogSize);
        for (int i = 0; i < HeartpickFormat.LegacyV1CatalogSize; i++)
        {
            string stableId = i < count ? $"char_{i:D3}" : $"legacy_v1:{i}";
            entries.Add(new HeartpickCharacterEntry(
                StableId: stableId,
                LegacyV1Index: i,
                Group: i < count ? "named" : "no_cards",
                HaaKey: i < count ? stableId : null,
                Named: i < count,
                Base: i < count,
                Name: $"Char {i}",
                Cn: $"角色{i}",
                Jp: "",
                Aliases: [],
                Guilds: ["summoners"],
                Schools: ["shinjuku"],
                Cards: [new HeartpickCardVariant(4, "fire", "slash")]));
        }
        return HeartpickCatalog.FromEntries(entries, legacyV1CatalogSize: HeartpickFormat.LegacyV1CatalogSize);
    }

    private static string Id(int i) => $"c{i:D3}";
    private static List<string> BuildIds(int n) => Enumerable.Range(0, n).Select(Id).ToList();

    private static void AssertNear(double expected, double actual, double tol, string? label = null)
    {
        double diff = Math.Abs(expected - actual);
        Assert.True(diff < tol, $"{label ?? "value"} mismatch: expected={expected:R}, actual={actual:R}, diff={diff:E3} >= {tol:E1}");
    }

    private static void AssertSequenceEqual<T>(IReadOnlyList<T> expected, IReadOnlyList<T> actual)
    {
        Assert.Equal(expected.Count, actual.Count, $"Sequence length mismatch: expected {expected.Count}, got {actual.Count}");
        for (int i = 0; i < expected.Count; i++)
            Assert.Equal(expected[i], actual[i], $"Sequence element [{i}] mismatch.");
    }
}

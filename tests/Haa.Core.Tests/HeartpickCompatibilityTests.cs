using Haa.Core.Config;
using Haa.Core.Tools.Heartpick;

namespace Haa.Core.Tests;

public static class HeartpickCompatibilityTests
{
    public static void Register(TestRunner runner)
    {
        ArgumentNullException.ThrowIfNull(runner);

        runner.Add("HeartpickState.StableIds_GoblinFireAndMermaidDark_PersistWithoutDrift", () =>
        {
            var catalog = BuildTestCatalog();
            var round = HeartpickEngine.CreateRound(
                HeartpickRoundType.Custom,
                ["moritaka", "shirou", "goblin:fire", "mermaid:dark"],
                seed: 123456,
                catalog.CatalogRevision);

            while (!round.Finished)
            {
                var question = HeartpickEngine.GetCurrentQuestion(round, out var model);
                round = HeartpickEngine.ApplyAnswer(round, question, HeartpickLogKind.Best, question[0], precomputedModel: model);
            }

            var state = new HeartpickToolState
            {
                CatalogRevision = catalog.CatalogRevision,
                Result = round
            };

            string json = HeartpickRoundCodec.SerializeState(state);
            Assert.True(HeartpickRoundCodec.TryDeserializeState(json, out var restored));
            Assert.NotNull(restored);
            Assert.NotNull(restored!.Result);
            Assert.Equal("moritaka", restored.Result!.Pool[0]);
            Assert.Equal("shirou", restored.Result.Pool[1]);
            Assert.Equal("goblin:fire", restored.Result.Pool[2]);
            Assert.Equal("mermaid:dark", restored.Result.Pool[3]);

            var standings = HeartpickEngine.Standings(restored.Result, catalog);
            Assert.True(standings.Any(r => r.StableId == "goblin:fire" && r.DisplayName == "哥布林（火）"));
            Assert.True(standings.Any(r => r.StableId == "mermaid:dark" && r.DisplayName == "美人鱼（冥）"));
        });

        runner.Add("HeartpickState.ToolStateStore_RoundTripPreservesForecastDraftAndResult", () =>
        {
            var catalog = BuildTestCatalog();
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

            string serialized = HeartpickRoundCodec.SerializeState(state);
            Assert.Contains("\"forecast\"", serialized);
            Assert.True(HeartpickRoundCodec.TryDeserializeState(serialized, out var parsed));
            Assert.NotNull(parsed);
            Assert.NotNull(parsed!.Draft);
            Assert.NotNull(parsed.Result);
            Assert.NotNull(parsed.Draft!.Log[0].Forecast);

            var tempDir = Path.Combine(Path.GetTempPath(), $"haa-hp-store-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                var store = new JsonToolStateStore(tempDir);
                store.Save(HeartpickFormat.ToolId, state);
                var loaded = store.Load(HeartpickFormat.ToolId, static () => new HeartpickToolState());
                Assert.Equal(HeartpickFormat.StateFormat, loaded.Format);
                Assert.Equal(HeartpickFormat.StateSchemaVersion, loaded.SchemaVersion);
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

        runner.Add("HeartpickState.MissingForecastDraft_ReplaysDeterministicallyOnDeserialize", () =>
        {
            var catalog = BuildTestCatalog();
            var pool = Enumerable.Range(0, 16).Select(i => catalog.Entries[i].StableId).ToList();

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

            var stripped = liveDraft.Clone();
            foreach (var entry in stripped.Log)
                entry.Forecast = null;

            string json = HeartpickRoundCodec.SerializeState(new HeartpickToolState { Draft = stripped });
            Assert.True(HeartpickRoundCodec.TryDeserializeState(json, out var restored));
            Assert.NotNull(restored?.Draft);

            var replayedDraft = restored!.Draft!;
            Assert.Equal(liveDraft.Log.Count, replayedDraft.Log.Count);
            for (int k = 0; k < liveDraft.Log.Count; k++)
            {
                var f1 = liveDraft.Log[k].Forecast!;
                var f2 = replayedDraft.Log[k].Forecast!;
                Assert.Equal(f1.Count, f2.Count);
                for (int j = 0; j < f1.Count; j++)
                    Assert.True(Math.Abs(f1[j] - f2[j]) < 1e-12, $"Replayed forecast mismatch at log[{k}][{j}]");
            }
        });

        runner.Add("HeartpickState.CorruptOrInvalidStateJson_RejectedSafely", () =>
        {
            Assert.False(HeartpickRoundCodec.TryDeserializeState("", out _));
            Assert.False(HeartpickRoundCodec.TryDeserializeState("{ broken json", out _));
            Assert.False(HeartpickRoundCodec.TryDeserializeState("""{"format":"unknown","schemaVersion":1}""", out _));
            Assert.False(HeartpickRoundCodec.TryDeserializeState("""{"format":"heartpick-haa-v2","schemaVersion":2}""", out _));
            Assert.False(HeartpickRoundCodec.TryDeserializeState(
                """{"format":"heartpick-haa-v2","schemaVersion":2,"draft":{"pool":["only_one"],"log":[],"finished":false}}""",
                out _));
        });

        runner.Add("HeartpickState.InvalidDraftDoesNotDiscardLastResult", () =>
        {
            var result = HeartpickEngine.CreateRound(HeartpickRoundType.Custom, ["goblin:fire", "moritaka"], 19);
            result = HeartpickEngine.ApplyAnswer(result, result.Pool, HeartpickLogKind.Best, "moritaka");
            var draft = result.Clone();
            draft.Finished = false;
            draft.Log[0].Best = "absent";

            var state = HeartpickRoundCodec.RestoreState(new HeartpickToolState { Draft = draft, Result = result });
            Assert.True(state.Draft is null);
            Assert.Equal("moritaka", state.Result!.Log[0].Best);
            Assert.False(ReferenceEquals(result, state.Result));
        });
    }

    private static HeartpickCatalog BuildTestCatalog()
    {
        var entries = new List<HeartpickCharacterEntry>(32)
        {
            new("moritaka", 0, "named", "moritaka", true, true, "Moritaka", "戌孝", "犬塚モリタカ", ["森高"], ["summoners"], ["shinjuku"], [new(3, "water", "slash"), new(5, "fire", "slash")]),
            new("shirou", 1, "named", "shirou", true, true, "Shiro", "志郎", "本居シロウ", ["志朗"], ["summoners"], ["shinjuku"], [new(3, "dark", "magic"), new(5, "light", "magic")]),
            new("goblin:fire", 317, "other_cards", "goblin:fire", false, true, "Red Oni", "哥布林（火）", "", [], ["summoners"], ["no_school"], [new(2, "fire", "thrust")]),
            new("mermaid:dark", 346, "other_cards", "mermaid:dark", false, true, "Nether Mermaid", "美人鱼（冥）", "", [], ["summoners"], ["no_school"], [new(2, "dark", "magic")]),
            new("legacy_v1:309", 309, "no_cards", null, false, false, "Wyrm", "", "", [], ["game_masters"], ["bukuro"], [])
        };

        for (int i = 5; i < 24; i++)
        {
            entries.Add(new HeartpickCharacterEntry(
                $"char_{i:D3}",
                i,
                "named",
                $"char_{i:D3}",
                true,
                true,
                $"Char {i}",
                $"角色{i}",
                "",
                [],
                ["summoners"],
                ["shinjuku"],
                [new(4, "fire", "slash")]));
        }

        return HeartpickCatalog.FromEntries(entries, HeartpickFormat.DefaultCatalogRevision, HeartpickFormat.LegacyV1CatalogSize);
    }
}

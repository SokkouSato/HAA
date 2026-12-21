using System.Text.Encodings.Web;
using System.Text.Json;

namespace Haa.Core.Tools.Heartpick;

/// <summary>
/// Internal state serialization and validation helper for Heartpick tool persistence
/// (config/tools/heartpick.json).
/// </summary>
public static class HeartpickRoundCodec
{
    public static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static string SerializeState(HeartpickToolState state)
        => JsonSerializer.Serialize(state, SerializerOptions);

    public static string SerializeRound(HeartpickRoundRecord round)
        => JsonSerializer.Serialize(round, SerializerOptions);

    public static bool TryDeserializeState(string json, out HeartpickToolState? state)
    {
        state = null;
        if (string.IsNullOrWhiteSpace(json))
            return false;
        try
        {
            var restored = RestoreState(JsonSerializer.Deserialize<HeartpickToolState>(json, SerializerOptions));
            if (restored.Draft is null && restored.Result is null)
                return false;
            state = restored;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    // Recover the two slots independently so a broken draft cannot discard the last board.
    public static HeartpickToolState RestoreState(HeartpickToolState? raw)
    {
        var state = new HeartpickToolState();
        if (raw is null || raw.Format != HeartpickFormat.StateFormat ||
            raw.SchemaVersion != HeartpickFormat.StateSchemaVersion)
            return state;

        if (!string.IsNullOrWhiteSpace(raw.CatalogRevision))
            state.CatalogRevision = raw.CatalogRevision;
        if (raw.Result is { Finished: true } result && ValidateRoundStructure(result))
            state.Result = result.Clone();
        if (raw.Draft is { Finished: false } draft && ValidateRoundStructure(draft))
            state.Draft = HeartpickEngine.ReplayMissingForecasts(draft, out _);
        return state;
    }

    public static bool ValidateRoundStructure(HeartpickRoundRecord? round)
    {
        if (round is null || round.Pool is null || round.Pool.Count < 2 || round.Log is null)
            return false;

        var poolSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in round.Pool)
        {
            if (string.IsNullOrWhiteSpace(id) || !poolSet.Add(id))
                return false;
        }

        if (round.Start < 0 || round.Start > round.Log.Count || round.End < round.Start)
            return false;

        if (round.Pin is not null && !poolSet.Contains(round.Pin))
            return false;

        if (round.Confirmed?.All(poolSet.Contains) == false ||
            round.Refine?.Ids?.All(poolSet.Contains) == false ||
            round.Light?.Kept?.All(poolSet.Contains) == false)
            return false;

        foreach (var e in round.Log)
        {
            if (e is null || e.Ids is null || e.Ids.Count == 0)
                return false;

            foreach (var id in e.Ids)
            {
                if (!poolSet.Contains(id))
                    return false;
            }

            if (e.Kind == HeartpickLogKind.Best &&
                (string.IsNullOrWhiteSpace(e.Best) || !e.Ids.Contains(e.Best, StringComparer.Ordinal)))
            {
                return false;
            }

            if (e.Worst is not null && !e.Ids.Contains(e.Worst, StringComparer.Ordinal))
                return false;
        }

        return true;
    }
}

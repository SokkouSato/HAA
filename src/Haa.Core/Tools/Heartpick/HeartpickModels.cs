using System.Text.Json;
using System.Text.Json.Serialization;

namespace Haa.Core.Tools.Heartpick;

public static class HeartpickFormat
{
    public const string ToolId = "heartpick";
    public const string StateFormat = "heartpick-haa-v2";
    public const int StateSchemaVersion = 2;
    public const int CatalogSchemaVersion = 1;
    public const int LegacyV1CatalogSize = 643;
    public const string DefaultCatalogRevision = "v1-643";
    public const string LegacyV1Prefix = "legacy_v1:";
}

[JsonConverter(typeof(HeartpickModeJsonConverter))]
public enum HeartpickMode
{
    Top,
    Full
}

[JsonConverter(typeof(HeartpickRoundTypeJsonConverter))]
public enum HeartpickRoundType
{
    Quick,
    Full,
    Custom,
    Refine
}

[JsonConverter(typeof(HeartpickLogKindJsonConverter))]
public enum HeartpickLogKind
{
    Best,
    Tie,
    Skip
}

[JsonConverter(typeof(HeartpickFeelingJsonConverter))]
public enum HeartpickFeeling
{
    Like,
    Indifferent
}

public enum HeartpickHistoryFilter
{
    Any,
    Top5,
    Top10,
    Ranked,
    Unseen
}

public sealed record HeartpickCardVariant(
    int Rarity,
    string Element,
    string Weapon);

public sealed record HeartpickCharacterEntry(
    string StableId,
    int? LegacyV1Index,
    string Group,
    string? HaaKey,
    bool Named,
    bool Base,
    string Name,
    string Cn,
    string Jp,
    IReadOnlyList<string> Aliases,
    IReadOnlyList<string> Guilds,
    IReadOnlyList<string> Schools,
    IReadOnlyList<HeartpickCardVariant> Cards,
    string IconPath = "")
{
    public string DisplayName => !string.IsNullOrWhiteSpace(Cn) ? Cn : Name;
    public bool HasLocalIcon => !string.IsNullOrWhiteSpace(IconPath);
    public bool IsLegacyUnmapped => HaaKey is null;

    private string? _searchBlob;
    public string SearchBlob => _searchBlob ??= BuildSearchBlob();

    private string BuildSearchBlob()
    {
        var parts = new List<string>(6 + Aliases.Count)
        {
            Cn,
            Name,
            Jp,
            StableId
        };
        if (!string.IsNullOrWhiteSpace(HaaKey))
            parts.Add(HaaKey);
        foreach (var alias in Aliases)
        {
            if (!string.IsNullOrWhiteSpace(alias))
                parts.Add(alias);
        }
        return string.Join(' ', parts.Where(static p => !string.IsNullOrWhiteSpace(p))).ToLowerInvariant();
    }
}

public sealed class HeartpickFilterCriteria
{
    public IReadOnlyCollection<int>? Stars { get; init; }
    public string? Guild { get; init; }
    public string? School { get; init; }
    public string? Element { get; init; }
    public string? Weapon { get; init; }
    public string? Query { get; init; }
    public HeartpickHistoryFilter History { get; init; } = HeartpickHistoryFilter.Any;
}

public sealed class HeartpickHistoryContext
{
    public static readonly HeartpickHistoryContext Empty = new(
        new Dictionary<string, int>(StringComparer.Ordinal),
        new HashSet<string>(StringComparer.Ordinal));

    public IReadOnlyDictionary<string, int> RanksByStableId { get; }
    public IReadOnlySet<string> SeenStableIds { get; }

    public HeartpickHistoryContext(
        IReadOnlyDictionary<string, int> ranksByStableId,
        IReadOnlySet<string> seenStableIds)
    {
        RanksByStableId = ranksByStableId;
        SeenStableIds = seenStableIds;
    }

    public static HeartpickHistoryContext FromRound(
        HeartpickRoundRecord? result,
        IReadOnlyList<HeartpickStandingRow>? standings = null)
    {
        if (result is null && (standings is null || standings.Count == 0))
            return Empty;

        var ranks = new Dictionary<string, int>(StringComparer.Ordinal);
        var effectiveStandings = standings ?? (result is not null ? HeartpickEngine.Standings(result) : []);
        foreach (var row in effectiveStandings)
        {
            ranks[row.StableId] = row.Rank;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (result is not null)
        {
            foreach (var entry in result.Log)
            {
                foreach (var id in entry.Ids)
                    seen.Add(id);
            }
            if (result.Light?.Kept is not null)
            {
                foreach (var id in result.Light.Kept)
                    seen.Add(id);
            }
        }

        return new HeartpickHistoryContext(ranks, seen);
    }
}

public sealed class HeartpickRefineState
{
    public int Start { get; set; }
    public int End { get; set; }
    public List<string>? Ids { get; set; }

    public HeartpickRefineState Clone() => new()
    {
        Start = Start,
        End = End,
        Ids = Ids is null ? null : [.. Ids]
    };
}

public sealed class HeartpickLightState
{
    public string? Phase { get; set; }
    public List<string>? Kept { get; set; }
    public List<string>? Source { get; set; }

    public HeartpickLightState Clone() => new()
    {
        Phase = Phase,
        Kept = Kept is null ? null : [.. Kept],
        Source = Source is null ? null : [.. Source]
    };
}

public sealed class HeartpickLogEntry
{
    public List<string> Ids { get; set; } = [];
    public HeartpickLogKind Kind { get; set; }
    public string? Best { get; set; }
    public string? Worst { get; set; }
    public bool Duel { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HeartpickFeeling? Feeling { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Refine { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Pin { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<double>? Forecast { get; set; }

    public HeartpickLogEntry Clone() => new()
    {
        Ids = [.. Ids],
        Kind = Kind,
        Best = Best,
        Worst = Worst,
        Duel = Duel,
        Feeling = Feeling,
        Refine = Refine,
        Pin = Pin,
        Forecast = Forecast is null ? null : [.. Forecast]
    };
}

public sealed class HeartpickRoundRecord
{
    public List<string> Pool { get; set; } = [];
    public int Seed { get; set; }
    public HeartpickMode Mode { get; set; } = HeartpickMode.Top;
    public int Policy { get; set; } = 2;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PolicyFrom { get; set; }

    public List<HeartpickLogEntry> Log { get; set; } = [];
    public HeartpickRoundType Type { get; set; } = HeartpickRoundType.Quick;
    public int Start { get; set; }
    public int End { get; set; }
    public bool Finished { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Pin { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Confirmed { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HeartpickRefineState? Refine { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HeartpickLightState? Light { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CatalogRevision { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? SavedAtUtc { get; set; }

    public HeartpickRoundRecord Clone() => new()
    {
        Pool = [.. Pool],
        Seed = Seed,
        Mode = Mode,
        Policy = Policy,
        PolicyFrom = PolicyFrom,
        Log = [.. Log.Select(static e => e.Clone())],
        Type = Type,
        Start = Start,
        End = End,
        Finished = Finished,
        Pin = Pin,
        Confirmed = Confirmed is null ? null : [.. Confirmed],
        Refine = Refine?.Clone(),
        Light = Light?.Clone(),
        CatalogRevision = CatalogRevision,
        SavedAtUtc = SavedAtUtc
    };
}

public sealed class HeartpickToolState
{
    public string Format { get; set; } = HeartpickFormat.StateFormat;
    public int SchemaVersion { get; set; } = HeartpickFormat.StateSchemaVersion;
    public string CatalogRevision { get; set; } = HeartpickFormat.DefaultCatalogRevision;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HeartpickRoundRecord? Draft { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HeartpickRoundRecord? Result { get; set; }

    public HeartpickToolState Clone() => new()
    {
        Format = Format,
        SchemaVersion = SchemaVersion,
        CatalogRevision = CatalogRevision,
        Draft = Draft?.Clone(),
        Result = Result?.Clone()
    };
}

public readonly record struct HeartpickRankBand(int Low, int High)
{
    public override string ToString() => $"{Low}-{High}";
}

public sealed record HeartpickShortlistResult(
    int[] Order,
    double[] Hits,
    double Miss,
    int PinIndex);

public sealed record HeartpickStandingRow(
    int Rank,
    string StableId,
    string DisplayName,
    double? Score,
    HeartpickRankBand? Range,
    int? LegacyV1Index = null);

internal sealed class HeartpickModeJsonConverter : JsonConverter<HeartpickMode>
{
    public override HeartpickMode Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = reader.GetString();
        if (string.Equals(value, "top", StringComparison.OrdinalIgnoreCase))
            return HeartpickMode.Top;
        if (string.Equals(value, "full", StringComparison.OrdinalIgnoreCase))
            return HeartpickMode.Full;
        throw new JsonException($"Invalid HeartpickMode value '{value}'.");
    }

    public override void Write(Utf8JsonWriter writer, HeartpickMode value, JsonSerializerOptions options)
        => writer.WriteStringValue(value == HeartpickMode.Top ? "top" : "full");
}

internal sealed class HeartpickRoundTypeJsonConverter : JsonConverter<HeartpickRoundType>
{
    public override HeartpickRoundType Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = reader.GetString();
        return value?.ToLowerInvariant() switch
        {
            "quick" => HeartpickRoundType.Quick,
            "full" => HeartpickRoundType.Full,
            "custom" => HeartpickRoundType.Custom,
            "refine" => HeartpickRoundType.Refine,
            _ => throw new JsonException($"Invalid HeartpickRoundType value '{value}'.")
        };
    }

    public override void Write(Utf8JsonWriter writer, HeartpickRoundType value, JsonSerializerOptions options)
        => writer.WriteStringValue(value switch
        {
            HeartpickRoundType.Quick => "quick",
            HeartpickRoundType.Full => "full",
            HeartpickRoundType.Custom => "custom",
            HeartpickRoundType.Refine => "refine",
            _ => "quick"
        });
}

internal sealed class HeartpickLogKindJsonConverter : JsonConverter<HeartpickLogKind>
{
    public override HeartpickLogKind Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = reader.GetString();
        return value?.ToLowerInvariant() switch
        {
            "best" => HeartpickLogKind.Best,
            "tie" => HeartpickLogKind.Tie,
            "skip" => HeartpickLogKind.Skip,
            _ => throw new JsonException($"Invalid HeartpickLogKind value '{value}'.")
        };
    }

    public override void Write(Utf8JsonWriter writer, HeartpickLogKind value, JsonSerializerOptions options)
        => writer.WriteStringValue(value switch
        {
            HeartpickLogKind.Best => "best",
            HeartpickLogKind.Tie => "tie",
            HeartpickLogKind.Skip => "skip",
            _ => "best"
        });
}

internal sealed class HeartpickFeelingJsonConverter : JsonConverter<HeartpickFeeling>
{
    public override HeartpickFeeling Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var value = reader.GetString();
        return value?.ToLowerInvariant() switch
        {
            "like" => HeartpickFeeling.Like,
            "indifferent" => HeartpickFeeling.Indifferent,
            _ => throw new JsonException($"Invalid HeartpickFeeling value '{value}'.")
        };
    }

    public override void Write(Utf8JsonWriter writer, HeartpickFeeling value, JsonSerializerOptions options)
        => writer.WriteStringValue(value == HeartpickFeeling.Like ? "like" : "indifferent");
}

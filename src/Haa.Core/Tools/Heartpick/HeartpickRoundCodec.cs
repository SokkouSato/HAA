using System.Text.Encodings.Web;
using System.Text.Json;

namespace Haa.Core.Tools.Heartpick;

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

    private static readonly JsonSerializerOptions CompactOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static string ExportV2(HeartpickToolState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var copy = state.Clone();
        copy.Format = HeartpickFormat.V2;
        copy.SchemaVersion = HeartpickFormat.V2SchemaVersion;
        return JsonSerializer.Serialize(copy, SerializerOptions);
    }

    public static string ExportV2Round(HeartpickRoundRecord round, string? catalogRevision = null)
    {
        ArgumentNullException.ThrowIfNull(round);
        var copy = round.Clone();
        copy.CatalogRevision ??= catalogRevision ?? HeartpickFormat.DefaultCatalogRevision;
        var doc = new HeartpickToolState
        {
            Format = HeartpickFormat.V2,
            SchemaVersion = HeartpickFormat.V2SchemaVersion,
            CatalogRevision = copy.CatalogRevision,
            Draft = copy.Finished ? null : copy,
            Result = copy.Finished ? copy : null
        };
        return JsonSerializer.Serialize(doc, SerializerOptions);
    }

    public static HeartpickImportResult ImportAuto(string json, HeartpickCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (string.IsNullOrWhiteSpace(json))
        {
            return InvalidResult("", HeartpickCodecErrors.InvalidJson, "导入的 JSON 内容为空。");
        }

        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return InvalidResult("", HeartpickCodecErrors.InvalidJson, "导入的 JSON 根节点不是对象。");

            string? format = doc.RootElement.TryGetProperty("format", out var fmtEl) && fmtEl.ValueKind == JsonValueKind.String
                ? fmtEl.GetString()
                : null;

            if (string.Equals(format, HeartpickFormat.V2, StringComparison.Ordinal))
                return ImportV2(json, catalog);
            if (string.Equals(format, HeartpickFormat.V1, StringComparison.Ordinal))
                return ImportV1(json, catalog);

            return InvalidResult(
                format ?? "",
                HeartpickCodecErrors.UnsupportedFormat,
                $"不支持的存档格式 '{format ?? "<missing>"}'，仅支持 '{HeartpickFormat.V2}' 或 '{HeartpickFormat.V1}'。");
        }
        catch (JsonException ex)
        {
            return InvalidResult("", HeartpickCodecErrors.InvalidJson, $"JSON 解析失败：{ex.Message}");
        }
    }

    public static HeartpickImportResult ImportV2(string json, HeartpickCatalog? catalog = null)
    {
        if (string.IsNullOrWhiteSpace(json))
            return InvalidResult(HeartpickFormat.V2, HeartpickCodecErrors.InvalidJson, "导入的 JSON 内容为空。");

        try
        {
            var toolState = JsonSerializer.Deserialize<HeartpickToolState>(json, SerializerOptions);
            if (toolState is null)
                return InvalidResult(HeartpickFormat.V2, HeartpickCodecErrors.InvalidJson, "无法反序列化 v2 存档。");

            if (!string.Equals(toolState.Format, HeartpickFormat.V2, StringComparison.Ordinal)
                || toolState.SchemaVersion != HeartpickFormat.V2SchemaVersion)
            {
                return InvalidResult(
                    toolState.Format ?? "",
                    HeartpickCodecErrors.UnsupportedFormat,
                    $"期望格式 '{HeartpickFormat.V2}' (schemaVersion=2)，实际为 '{toolState.Format}' (schemaVersion={toolState.SchemaVersion})。");
            }

            var activeRound = toolState.Draft ?? toolState.Result;
            if (activeRound is null)
            {
                return InvalidResult(
                    HeartpickFormat.V2,
                    HeartpickCodecErrors.InvalidRoundData,
                    "v2 存档中不包含有效的 draft 或 result。");
            }

            if (!ValidateStableRoundStructure(activeRound, out var structureError))
            {
                return InvalidResult(
                    HeartpickFormat.V2,
                    HeartpickCodecErrors.InvalidRoundData,
                    structureError);
            }

            int replayed = 0;
            if (toolState.Draft is not null && !toolState.Draft.Finished)
            {
                toolState.Draft = HeartpickEngine.ReplayMissingForecasts(toolState.Draft, out replayed);
                activeRound = toolState.Draft;
            }

            int unmappedCount = CountUnmappedEntries(activeRound.Pool, catalog);
            return new HeartpickImportResult(
                Mode: HeartpickImportMode.FullEditable,
                SourceFormat: HeartpickFormat.V2,
                Round: activeRound.Clone(),
                ToolState: toolState.Clone(),
                Snapshot: null,
                Mismatches: [],
                ErrorCode: null,
                Message: null,
                ForecastsReplayed: replayed > 0,
                UnmappedLegacyCount: unmappedCount);
        }
        catch (JsonException ex)
        {
            return InvalidResult(HeartpickFormat.V2, HeartpickCodecErrors.InvalidJson, $"v2 JSON 解析失败：{ex.Message}");
        }
    }

    public static HeartpickImportResult ImportV1(string json, HeartpickCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (string.IsNullOrWhiteSpace(json))
            return InvalidResult(HeartpickFormat.V1, HeartpickCodecErrors.InvalidJson, "导入的 JSON 内容为空。");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
        }
        catch (JsonException ex)
        {
            return InvalidResult(HeartpickFormat.V1, HeartpickCodecErrors.InvalidJson, $"v1 JSON 解析失败：{ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return InvalidResult(HeartpickFormat.V1, HeartpickCodecErrors.InvalidJson, "v1 存档根节点必须是 JSON 对象。");

            string? format = root.TryGetProperty("format", out var fmtEl) && fmtEl.ValueKind == JsonValueKind.String
                ? fmtEl.GetString()
                : null;
            if (!string.Equals(format, HeartpickFormat.V1, StringComparison.Ordinal))
            {
                return InvalidResult(
                    format ?? "",
                    HeartpickCodecErrors.UnsupportedFormat,
                    $"存档格式不是 '{HeartpickFormat.V1}'（实际为 '{format ?? "<missing>"}'）。");
            }

            var snapshotRows = ParseV1SnapshotRows(root);

            int? catalogSize = root.TryGetProperty("catalog", out var catEl) && catEl.ValueKind == JsonValueKind.Number && catEl.TryGetInt32(out int cs)
                ? cs
                : null;

            if (catalogSize != HeartpickFormat.LegacyV1CatalogSize)
            {
                string msg = $"旧版存档声明的目录规模为 {(catalogSize?.ToString() ?? "未知")}，与受支持的 v1 目录规模（{HeartpickFormat.LegacyV1CatalogSize}）不一致，禁止按位置猜测角色。已降级为只读榜单快照，精排与续答已锁定禁用。";
                var snap = new HeartpickReadOnlySnapshot(
                    HeartpickFormat.V1,
                    catalogSize,
                    HeartpickCodecErrors.UnsupportedV1CatalogSize,
                    msg,
                    snapshotRows);
                return new HeartpickImportResult(
                    Mode: HeartpickImportMode.ReadOnlySnapshot,
                    SourceFormat: HeartpickFormat.V1,
                    Round: null,
                    ToolState: null,
                    Snapshot: snap,
                    Mismatches: [],
                    ErrorCode: HeartpickCodecErrors.UnsupportedV1CatalogSize,
                    Message: msg);
            }

            if (catalog.IsDegraded
                || catalog.LegacyV1CatalogSize != HeartpickFormat.LegacyV1CatalogSize
                || catalog.ByLegacyV1Index.Count < HeartpickFormat.LegacyV1CatalogSize)
            {
                string msg = "本地 v1 角色映射目录不可用或不完整，禁止按位置猜测角色。已降级为只读榜单快照，精排与续答已锁定禁用。";
                var snap = new HeartpickReadOnlySnapshot(
                    HeartpickFormat.V1,
                    catalogSize,
                    HeartpickCodecErrors.CatalogUnavailable,
                    msg,
                    snapshotRows);
                return new HeartpickImportResult(
                    Mode: HeartpickImportMode.ReadOnlySnapshot,
                    SourceFormat: HeartpickFormat.V1,
                    Round: null,
                    ToolState: null,
                    Snapshot: snap,
                    Mismatches: [],
                    ErrorCode: HeartpickCodecErrors.CatalogUnavailable,
                    Message: msg);
            }

            var mismatches = new List<HeartpickIdentityMismatch>();

            // 1. Validate pool indices
            if (!TryParseIntList(root, "pool", out var rawPool) || rawPool.Count < 2)
            {
                return BuildMismatchResult(
                    catalogSize,
                    snapshotRows,
                    mismatches,
                    HeartpickCodecErrors.IndexClosureViolation,
                    "v1 存档缺少有效的 pool 数组（至少需要 2 名角色）。");
            }

            var poolSet = new HashSet<int>();
            foreach (int id in rawPool)
            {
                if (!catalog.TryGetByLegacyV1Index(id, out _))
                {
                    mismatches.Add(new HeartpickIdentityMismatch(id, null, "", "", $"pool 中包含越界或未知的 v1 下标 {id}。"));
                }
                else if (!poolSet.Add(id))
                {
                    mismatches.Add(new HeartpickIdentityMismatch(id, null, "", "", $"pool 中包含重复的 v1 下标 {id}。"));
                }
            }

            // 2. Validate pin / confirmed / refine.ids / light.kept / light.source closure
            int? rawPin = null;
            if (root.TryGetProperty("pin", out var pinEl) && pinEl.ValueKind != JsonValueKind.Null)
            {
                if (pinEl.ValueKind != JsonValueKind.Number || !pinEl.TryGetInt32(out int p))
                {
                    mismatches.Add(new HeartpickIdentityMismatch(-1, null, "", "", "pin 字段不是有效的整数下标。"));
                }
                else
                {
                    rawPin = p;
                    if (!catalog.TryGetByLegacyV1Index(p, out _) || !poolSet.Contains(p))
                        mismatches.Add(new HeartpickIdentityMismatch(p, null, "", "", $"pin={p} 不在 pool 闭合范围内。"));
                }
            }

            List<int>? rawConfirmed = null;
            if (root.TryGetProperty("confirmed", out var confEl) && confEl.ValueKind != JsonValueKind.Null)
            {
                if (!TryParseIntArrayElement(confEl, out rawConfirmed))
                {
                    mismatches.Add(new HeartpickIdentityMismatch(-1, null, "", "", "confirmed 字段格式无效。"));
                }
                else
                {
                    foreach (int id in rawConfirmed)
                    {
                        if (!catalog.TryGetByLegacyV1Index(id, out _) || !poolSet.Contains(id))
                            mismatches.Add(new HeartpickIdentityMismatch(id, null, "", "", $"confirmed 中的下标 {id} 不在 pool 闭合范围内。"));
                    }
                }
            }

            HeartpickRefineState? mappedRefine = null;
            if (root.TryGetProperty("refine", out var refEl) && refEl.ValueKind != JsonValueKind.Null)
            {
                if (refEl.ValueKind != JsonValueKind.Object)
                {
                    mismatches.Add(new HeartpickIdentityMismatch(-1, null, "", "", "refine 字段格式无效。"));
                }
                else
                {
                    int rStart = refEl.TryGetProperty("start", out var rsEl) && rsEl.TryGetInt32(out int rs) ? rs : 0;
                    int rEnd = refEl.TryGetProperty("end", out var reEl) && reEl.TryGetInt32(out int re) ? re : 0;
                    List<string>? rIds = null;
                    if (refEl.TryGetProperty("ids", out var rIdsEl) && rIdsEl.ValueKind != JsonValueKind.Null)
                    {
                        if (!TryParseIntArrayElement(rIdsEl, out var rawRefIds))
                        {
                            mismatches.Add(new HeartpickIdentityMismatch(-1, null, "", "", "refine.ids 字段格式无效。"));
                        }
                        else
                        {
                            rIds = new List<string>(rawRefIds.Count);
                            foreach (int id in rawRefIds)
                            {
                                if (!catalog.TryGetByLegacyV1Index(id, out var entry) || !poolSet.Contains(id))
                                    mismatches.Add(new HeartpickIdentityMismatch(id, null, "", "", $"refine.ids 中的下标 {id} 不在 pool 闭合范围内。"));
                                else
                                    rIds.Add(entry.StableId);
                            }
                        }
                    }

                    mappedRefine = new HeartpickRefineState { Start = rStart, End = rEnd, Ids = rIds };
                }
            }

            HeartpickLightState? mappedLight = null;
            if (root.TryGetProperty("light", out var lightEl) && lightEl.ValueKind == JsonValueKind.Object)
            {
                string? phase = lightEl.TryGetProperty("phase", out var phEl) && phEl.ValueKind == JsonValueKind.String ? phEl.GetString() : null;
                List<string>? kept = null;
                if (lightEl.TryGetProperty("kept", out var keptEl) && keptEl.ValueKind != JsonValueKind.Null)
                {
                    if (!TryParseIntArrayElement(keptEl, out var rawKept))
                    {
                        mismatches.Add(new HeartpickIdentityMismatch(-1, null, "", "", "light.kept 字段格式无效。"));
                    }
                    else
                    {
                        kept = new List<string>(rawKept.Count);
                        foreach (int id in rawKept)
                        {
                            if (!catalog.TryGetByLegacyV1Index(id, out var entry) || !poolSet.Contains(id))
                                mismatches.Add(new HeartpickIdentityMismatch(id, null, "", "", $"light.kept 中的下标 {id} 不在 pool 闭合范围内。"));
                            else
                                kept.Add(entry.StableId);
                        }
                    }
                }

                List<string>? source = null;
                if (lightEl.TryGetProperty("source", out var srcEl) && srcEl.ValueKind != JsonValueKind.Null)
                {
                    if (!TryParseIntArrayElement(srcEl, out var rawSrc))
                    {
                        mismatches.Add(new HeartpickIdentityMismatch(-1, null, "", "", "light.source 字段格式无效。"));
                    }
                    else
                    {
                        source = new List<string>(rawSrc.Count);
                        foreach (int id in rawSrc)
                        {
                            if (!catalog.TryGetByLegacyV1Index(id, out var entry))
                                mismatches.Add(new HeartpickIdentityMismatch(id, null, "", "", $"light.source 中的下标 {id} 超出目录范围。"));
                            else
                                source.Add(entry.StableId);
                        }
                    }
                }

                mappedLight = new HeartpickLightState { Phase = phase, Kept = kept, Source = source };
            }

            // 3. Validate log entries and index closure
            if (!root.TryGetProperty("log", out var logEl) || logEl.ValueKind != JsonValueKind.Array)
            {
                return BuildMismatchResult(
                    catalogSize,
                    snapshotRows,
                    mismatches,
                    HeartpickCodecErrors.IndexClosureViolation,
                    "v1 存档缺少有效的 log 数组。");
            }

            var mappedLog = new List<HeartpickLogEntry>(logEl.GetArrayLength());
            int logIdx = 0;
            foreach (var item in logEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    mismatches.Add(new HeartpickIdentityMismatch(-1, null, "", "", $"log[{logIdx}] 不是有效的对象。"));
                    logIdx++;
                    continue;
                }

                if (!TryParseIntList(item, "ids", out var entryRawIds) || entryRawIds.Count == 0)
                {
                    mismatches.Add(new HeartpickIdentityMismatch(-1, null, "", "", $"log[{logIdx}].ids 缺失或为空。"));
                    logIdx++;
                    continue;
                }

                var entryIdsSet = new HashSet<int>();
                var entryStableIds = new List<string>(entryRawIds.Count);
                foreach (int id in entryRawIds)
                {
                    if (!catalog.TryGetByLegacyV1Index(id, out var entry) || !poolSet.Contains(id))
                    {
                        mismatches.Add(new HeartpickIdentityMismatch(id, null, "", "", $"log[{logIdx}].ids 中的下标 {id} 不在 pool 闭合范围内。"));
                    }
                    else
                    {
                        entryIdsSet.Add(id);
                        entryStableIds.Add(entry.StableId);
                    }
                }

                string? kindStr = item.TryGetProperty("kind", out var kindEl) && kindEl.ValueKind == JsonValueKind.String
                    ? kindEl.GetString()
                    : null;
                if (!TryParseLogKind(kindStr, out var kind))
                {
                    mismatches.Add(new HeartpickIdentityMismatch(-1, null, "", "", $"log[{logIdx}].kind 值 '{kindStr}' 无效。"));
                    logIdx++;
                    continue;
                }

                string? bestStable = null;
                if (item.TryGetProperty("best", out var bestEl) && bestEl.ValueKind != JsonValueKind.Null)
                {
                    if (bestEl.ValueKind != JsonValueKind.Number || !bestEl.TryGetInt32(out int bestId))
                    {
                        mismatches.Add(new HeartpickIdentityMismatch(-1, null, "", "", $"log[{logIdx}].best 不是有效的整数下标。"));
                    }
                    else if (!catalog.TryGetByLegacyV1Index(bestId, out var bestEntry) || !entryIdsSet.Contains(bestId))
                    {
                        mismatches.Add(new HeartpickIdentityMismatch(bestId, null, "", "", $"log[{logIdx}].best={bestId} 不在当前题目的 ids 闭合范围内。"));
                    }
                    else
                    {
                        bestStable = bestEntry.StableId;
                    }
                }
                else if (kind == HeartpickLogKind.Best)
                {
                    mismatches.Add(new HeartpickIdentityMismatch(-1, null, "", "", $"log[{logIdx}] 为 best 记录但缺少 best 下标。"));
                }

                string? worstStable = null;
                if (item.TryGetProperty("worst", out var worstEl) && worstEl.ValueKind != JsonValueKind.Null)
                {
                    if (worstEl.ValueKind != JsonValueKind.Number || !worstEl.TryGetInt32(out int worstId))
                    {
                        mismatches.Add(new HeartpickIdentityMismatch(-1, null, "", "", $"log[{logIdx}].worst 不是有效的整数下标。"));
                    }
                    else if (!catalog.TryGetByLegacyV1Index(worstId, out var worstEntry) || !entryIdsSet.Contains(worstId))
                    {
                        mismatches.Add(new HeartpickIdentityMismatch(worstId, null, "", "", $"log[{logIdx}].worst={worstId} 不在当前题目的 ids 闭合范围内。"));
                    }
                    else
                    {
                        worstStable = worstEntry.StableId;
                    }
                }

                string? entryPinStable = null;
                if (item.TryGetProperty("pin", out var epinEl) && epinEl.ValueKind != JsonValueKind.Null)
                {
                    if (epinEl.ValueKind != JsonValueKind.Number || !epinEl.TryGetInt32(out int epinId))
                    {
                        mismatches.Add(new HeartpickIdentityMismatch(-1, null, "", "", $"log[{logIdx}].pin 不是有效的整数下标。"));
                    }
                    else if (!catalog.TryGetByLegacyV1Index(epinId, out var epinEntry) || !poolSet.Contains(epinId))
                    {
                        mismatches.Add(new HeartpickIdentityMismatch(epinId, null, "", "", $"log[{logIdx}].pin={epinId} 不在 pool 闭合范围内。"));
                    }
                    else
                    {
                        entryPinStable = epinEntry.StableId;
                    }
                }

                HeartpickFeeling? feeling = null;
                if (item.TryGetProperty("feeling", out var feelEl) && feelEl.ValueKind == JsonValueKind.String)
                {
                    var fs = feelEl.GetString();
                    if (string.Equals(fs, "like", StringComparison.OrdinalIgnoreCase))
                        feeling = HeartpickFeeling.Like;
                    else if (string.Equals(fs, "indifferent", StringComparison.OrdinalIgnoreCase))
                        feeling = HeartpickFeeling.Indifferent;
                }

                bool duel = item.TryGetProperty("duel", out var duelEl) && duelEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? duelEl.GetBoolean()
                    : entryStableIds.Count == 2;

                bool? refineFlag = item.TryGetProperty("refine", out var rfEl) && rfEl.ValueKind == JsonValueKind.True
                    ? true
                    : null;

                List<double>? forecast = null;
                if (item.TryGetProperty("forecast", out var fcEl) && fcEl.ValueKind == JsonValueKind.Array)
                {
                    forecast = new List<double>(fcEl.GetArrayLength());
                    foreach (var v in fcEl.EnumerateArray())
                    {
                        if (v.TryGetDouble(out double dv))
                            forecast.Add(dv);
                    }
                }

                mappedLog.Add(new HeartpickLogEntry
                {
                    Ids = entryStableIds,
                    Kind = kind,
                    Best = bestStable,
                    Worst = worstStable,
                    Duel = duel,
                    Feeling = feeling,
                    Refine = refineFlag,
                    Pin = entryPinStable,
                    Forecast = forecast
                });
                logIdx++;
            }

            if (mismatches.Count > 0)
            {
                return BuildMismatchResult(
                    catalogSize,
                    snapshotRows,
                    mismatches,
                    HeartpickCodecErrors.IndexClosureViolation,
                    $"v1 存档存在 {mismatches.Count} 处下标越界或闭合校验失败，已降级为只读模式，禁止继续精排或静默重排。");
            }

            // 4. Cross-check (id, name) for every item in ranking[] against catalog.ByLegacyV1Index[id]
            if (root.TryGetProperty("ranking", out var rankArr) && rankArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var rowEl in rankArr.EnumerateArray())
                {
                    if (rowEl.ValueKind != JsonValueKind.Object)
                        continue;

                    if (!rowEl.TryGetProperty("id", out var idEl) || !idEl.TryGetInt32(out int id))
                    {
                        mismatches.Add(new HeartpickIdentityMismatch(-1, null, "", "", "ranking 中存在缺少有效整数 id 的记录。"));
                        continue;
                    }

                    if (!catalog.TryGetByLegacyV1Index(id, out var expectedEntry))
                    {
                        mismatches.Add(new HeartpickIdentityMismatch(id, null, "", "", $"ranking 中包含越界 id={id}。"));
                        continue;
                    }

                    if (!poolSet.Contains(id))
                    {
                        mismatches.Add(new HeartpickIdentityMismatch(
                            id,
                            rowEl.TryGetProperty("name", out var nEl2) && nEl2.ValueKind == JsonValueKind.String ? nEl2.GetString() : null,
                            expectedEntry.DisplayName,
                            expectedEntry.Name,
                            $"ranking 中的 id={id} 不在 pool 中。"));
                        continue;
                    }

                    string? importedName = rowEl.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String
                        ? nameEl.GetString()
                        : null;

                    if (!MatchesCatalogIdentityName(importedName, expectedEntry))
                    {
                        mismatches.Add(new HeartpickIdentityMismatch(
                            id,
                            importedName,
                            expectedEntry.DisplayName,
                            expectedEntry.Name,
                            $"id={id} 身份姓名校验失败：存档为 '{importedName ?? "<null>"}'，目录期望 '{expectedEntry.DisplayName}' / '{expectedEntry.Name}'。"));
                    }
                }
            }

            if (mismatches.Count > 0)
            {
                return BuildMismatchResult(
                    catalogSize,
                    snapshotRows,
                    mismatches,
                    HeartpickCodecErrors.IdentityNameMismatch,
                    $"v1 存档姓名交叉校验失败（共 {mismatches.Count} 处不匹配，首项：{mismatches[0].Detail}），已降级为只读模式，绝不静默重排或替换角色。");
            }

            // 5. Build mapped HeartpickRoundRecord
            var mappedPool = new List<string>(rawPool.Count);
            int unmappedCount = 0;
            foreach (int id in rawPool)
            {
                var entry = catalog.ByLegacyV1Index[id];
                mappedPool.Add(entry.StableId);
                if (entry.IsLegacyUnmapped)
                    unmappedCount++;
            }

            int seed = root.TryGetProperty("seed", out var seedEl) && seedEl.TryGetInt32(out int sVal) ? sVal : 2;
            string? modeStr = root.TryGetProperty("mode", out var modeEl) && modeEl.ValueKind == JsonValueKind.String ? modeEl.GetString() : null;
            var mode = string.Equals(modeStr, "full", StringComparison.OrdinalIgnoreCase) ? HeartpickMode.Full : HeartpickMode.Top;
            int policy = root.TryGetProperty("policy", out var polEl) && polEl.TryGetInt32(out int polVal)
                ? polVal
                : (mode == HeartpickMode.Top ? 2 : 1);
            int? policyFrom = root.TryGetProperty("policyFrom", out var pfEl) && pfEl.ValueKind == JsonValueKind.Number && pfEl.TryGetInt32(out int pfVal)
                ? pfVal
                : null;

            string? typeStr = root.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String ? typeEl.GetString() : null;
            var roundType = typeStr?.ToLowerInvariant() switch
            {
                "full" => HeartpickRoundType.Full,
                "custom" => HeartpickRoundType.Custom,
                "refine" => HeartpickRoundType.Refine,
                _ => HeartpickRoundType.Quick
            };

            int start = root.TryGetProperty("start", out var stEl) && stEl.TryGetInt32(out int stVal) ? stVal : 0;
            int end = root.TryGetProperty("end", out var enEl) && enEl.TryGetInt32(out int enVal) ? enVal : mappedLog.Count;
            bool finished = root.TryGetProperty("finished", out var finEl) && finEl.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? finEl.GetBoolean()
                : mappedLog.Count >= end;

            var record = new HeartpickRoundRecord
            {
                Pool = mappedPool,
                Seed = seed,
                Mode = mode,
                Policy = policy,
                PolicyFrom = policyFrom,
                Log = mappedLog,
                Type = roundType,
                Start = start,
                End = end,
                Finished = finished,
                Pin = rawPin is int rp ? catalog.ByLegacyV1Index[rp].StableId : null,
                Confirmed = rawConfirmed?.Select(id => catalog.ByLegacyV1Index[id].StableId).ToList(),
                Refine = mappedRefine,
                Light = mappedLight,
                CatalogRevision = catalog.CatalogRevision
            };

            int replayedCount = 0;
            if (!record.Finished)
            {
                record = HeartpickEngine.ReplayMissingForecasts(record, out replayedCount);
            }

            return new HeartpickImportResult(
                Mode: HeartpickImportMode.FullEditable,
                SourceFormat: HeartpickFormat.V1,
                Round: record,
                ToolState: null,
                Snapshot: null,
                Mismatches: [],
                ErrorCode: null,
                Message: null,
                ForecastsReplayed: replayedCount > 0,
                UnmappedLegacyCount: unmappedCount);
        }
    }

    public static bool TryExportV1(
        HeartpickRoundRecord round,
        HeartpickCatalog catalog,
        out string json,
        out string? errorCode)
        => TryExportV1(round, catalog, out json, out errorCode, out _);

    public static bool TryExportV1(
        HeartpickRoundRecord round,
        HeartpickCatalog catalog,
        out string json,
        out string? errorCode,
        out IReadOnlyList<string> unmappableStableIds)
    {
        ArgumentNullException.ThrowIfNull(round);
        ArgumentNullException.ThrowIfNull(catalog);

        json = string.Empty;
        if (catalog.IsDegraded || catalog.LegacyV1CatalogSize != HeartpickFormat.LegacyV1CatalogSize)
        {
            errorCode = HeartpickCodecErrors.CatalogV1Unavailable;
            unmappableStableIds = [];
            return false;
        }

        var referenced = CollectAllReferencedStableIds(round);
        var stableToLegacy = new Dictionary<string, int>(referenced.Count, StringComparer.Ordinal);
        var unmappable = new List<string>();

        foreach (var stableId in referenced)
        {
            if (catalog.TryGetByStableId(stableId, out var entry)
                && entry.LegacyV1Index is int idx
                && idx >= 0
                && idx < HeartpickFormat.LegacyV1CatalogSize
                && catalog.TryGetByLegacyV1Index(idx, out var back)
                && string.Equals(back.StableId, stableId, StringComparison.Ordinal))
            {
                stableToLegacy[stableId] = idx;
            }
            else
            {
                unmappable.Add(stableId);
            }
        }

        if (unmappable.Count > 0)
        {
            errorCode = HeartpickCodecErrors.UnmappableNewCharacters;
            unmappableStableIds = unmappable;
            return false;
        }

        var standings = HeartpickEngine.Standings(round, catalog);
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["pool"] = round.Pool.Select(id => stableToLegacy[id]).ToList(),
            ["seed"] = round.Seed,
            ["mode"] = round.Mode == HeartpickMode.Top ? "top" : "full",
            ["policy"] = round.Policy,
            ["log"] = round.Log.Select(e => BuildV1LogObject(e, stableToLegacy)).ToList(),
            ["type"] = round.Type switch
            {
                HeartpickRoundType.Quick => "quick",
                HeartpickRoundType.Full => "full",
                HeartpickRoundType.Custom => "custom",
                HeartpickRoundType.Refine => "refine",
                _ => "quick"
            },
            ["start"] = round.Start,
            ["end"] = round.End,
            ["finished"] = round.Finished,
            ["format"] = HeartpickFormat.V1,
            ["catalog"] = HeartpickFormat.LegacyV1CatalogSize,
            ["ranking"] = standings.Select(r => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["rank"] = r.Rank,
                ["id"] = stableToLegacy[r.StableId],
                ["name"] = r.DisplayName,
                ["score"] = r.Score,
                ["range"] = r.Range is HeartpickRankBand band ? new[] { band.Low, band.High } : null
            }).ToList()
        };

        if (round.PolicyFrom is int pf)
            payload["policyFrom"] = pf;
        if (round.Pin is not null)
            payload["pin"] = stableToLegacy[round.Pin];
        if (round.Confirmed is not null)
            payload["confirmed"] = round.Confirmed.Select(id => stableToLegacy[id]).ToList();
        if (round.Refine is not null)
        {
            var refObj = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["start"] = round.Refine.Start,
                ["end"] = round.Refine.End
            };
            if (round.Refine.Ids is not null)
                refObj["ids"] = round.Refine.Ids.Select(id => stableToLegacy[id]).ToList();
            payload["refine"] = refObj;
        }
        if (round.Light is not null)
        {
            var lightObj = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (round.Light.Phase is not null)
                lightObj["phase"] = round.Light.Phase;
            if (round.Light.Kept is not null)
                lightObj["kept"] = round.Light.Kept.Select(id => stableToLegacy[id]).ToList();
            if (round.Light.Source is not null)
                lightObj["source"] = round.Light.Source.Select(id => stableToLegacy[id]).ToList();
            payload["light"] = lightObj;
        }

        json = JsonSerializer.Serialize(payload, CompactOptions);
        errorCode = null;
        unmappableStableIds = [];
        return true;
    }

    private static Dictionary<string, object?> BuildV1LogObject(
        HeartpickLogEntry entry,
        Dictionary<string, int> stableToLegacy)
    {
        var obj = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["ids"] = entry.Ids.Select(id => stableToLegacy[id]).ToList(),
            ["kind"] = entry.Kind switch
            {
                HeartpickLogKind.Best => "best",
                HeartpickLogKind.Tie => "tie",
                HeartpickLogKind.Skip => "skip",
                _ => "best"
            },
            ["best"] = entry.Best is not null ? stableToLegacy[entry.Best] : null,
            ["worst"] = entry.Worst is not null ? stableToLegacy[entry.Worst] : null,
            ["duel"] = entry.Duel
        };

        if (entry.Feeling is HeartpickFeeling f)
            obj["feeling"] = f == HeartpickFeeling.Like ? "like" : "indifferent";
        if (entry.Refine == true)
            obj["refine"] = true;
        if (entry.Pin is not null)
            obj["pin"] = stableToLegacy[entry.Pin];

        // Intentionally strip forecast on v1 export to match JS download().
        return obj;
    }

    private static HashSet<string> CollectAllReferencedStableIds(HeartpickRoundRecord round)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in round.Pool)
            ids.Add(id);
        if (round.Pin is not null)
            ids.Add(round.Pin);
        if (round.Confirmed is not null)
        {
            foreach (var id in round.Confirmed)
                ids.Add(id);
        }
        if (round.Refine?.Ids is not null)
        {
            foreach (var id in round.Refine.Ids)
                ids.Add(id);
        }
        if (round.Light?.Kept is not null)
        {
            foreach (var id in round.Light.Kept)
                ids.Add(id);
        }
        if (round.Light?.Source is not null)
        {
            foreach (var id in round.Light.Source)
                ids.Add(id);
        }
        foreach (var entry in round.Log)
        {
            foreach (var id in entry.Ids)
                ids.Add(id);
            if (entry.Best is not null)
                ids.Add(entry.Best);
            if (entry.Worst is not null)
                ids.Add(entry.Worst);
            if (entry.Pin is not null)
                ids.Add(entry.Pin);
        }
        return ids;
    }

    private static bool MatchesCatalogIdentityName(string? importedName, HeartpickCharacterEntry expected)
    {
        if (string.IsNullOrWhiteSpace(importedName))
            return string.IsNullOrWhiteSpace(expected.DisplayName) && string.IsNullOrWhiteSpace(expected.Name);

        if (string.Equals(importedName, expected.DisplayName, StringComparison.Ordinal))
            return true;
        if (!string.IsNullOrWhiteSpace(expected.Cn) && string.Equals(importedName, expected.Cn, StringComparison.Ordinal))
            return true;
        if (!string.IsNullOrWhiteSpace(expected.Name) && string.Equals(importedName, expected.Name, StringComparison.Ordinal))
            return true;
        return false;
    }

    private static List<HeartpickSnapshotRow> ParseV1SnapshotRows(JsonElement root)
    {
        var rows = new List<HeartpickSnapshotRow>();
        if (!root.TryGetProperty("ranking", out var rankArr) || rankArr.ValueKind != JsonValueKind.Array)
            return rows;

        int fallbackRank = 1;
        foreach (var item in rankArr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;

            int rank = item.TryGetProperty("rank", out var rEl) && rEl.TryGetInt32(out int rv) ? rv : fallbackRank;
            int? legacyId = item.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number && idEl.TryGetInt32(out int iv)
                ? iv
                : null;
            string name = item.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String
                ? nEl.GetString() ?? ""
                : "";
            double? score = item.TryGetProperty("score", out var sEl) && sEl.ValueKind == JsonValueKind.Number && sEl.TryGetDouble(out double sv)
                ? sv
                : null;

            HeartpickRankBand? band = null;
            if (item.TryGetProperty("range", out var rgEl) && rgEl.ValueKind == JsonValueKind.Array && rgEl.GetArrayLength() >= 2)
            {
                if (rgEl[0].TryGetInt32(out int low) && rgEl[1].TryGetInt32(out int high))
                    band = new HeartpickRankBand(low, high);
            }

            rows.Add(new HeartpickSnapshotRow(rank, legacyId, name, score, band));
            fallbackRank++;
        }

        return rows;
    }

    private static bool ValidateStableRoundStructure(HeartpickRoundRecord round, out string error)
    {
        error = "";
        if (round.Pool is null || round.Pool.Count < 2)
        {
            error = "pool 必须包含至少 2 个角色。";
            return false;
        }

        var poolSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in round.Pool)
        {
            if (string.IsNullOrWhiteSpace(id) || !poolSet.Add(id))
            {
                error = $"pool 中包含空或重复的角色标识 '{id}'。";
                return false;
            }
        }

        if (round.Pin is not null && !poolSet.Contains(round.Pin))
        {
            error = $"pin '{round.Pin}' 不在 pool 中。";
            return false;
        }

        if (round.Confirmed is not null)
        {
            foreach (var id in round.Confirmed)
            {
                if (!poolSet.Contains(id))
                {
                    error = $"confirmed 中的 '{id}' 不在 pool 中。";
                    return false;
                }
            }
        }

        if (round.Log is null)
        {
            error = "log 不能为空。";
            return false;
        }

        for (int i = 0; i < round.Log.Count; i++)
        {
            var e = round.Log[i];
            if (e.Ids is null || e.Ids.Count == 0)
            {
                error = $"log[{i}].ids 不能为空。";
                return false;
            }
            foreach (var id in e.Ids)
            {
                if (!poolSet.Contains(id))
                {
                    error = $"log[{i}].ids 中的 '{id}' 不在 pool 中。";
                    return false;
                }
            }
            if (e.Kind == HeartpickLogKind.Best && (e.Best is null || !e.Ids.Contains(e.Best, StringComparer.Ordinal)))
            {
                error = $"log[{i}].best 不在当前题目的 ids 中。";
                return false;
            }
            if (e.Worst is not null && !e.Ids.Contains(e.Worst, StringComparer.Ordinal))
            {
                error = $"log[{i}].worst 不在当前题目的 ids 中。";
                return false;
            }
        }

        return true;
    }

    private static int CountUnmappedEntries(IReadOnlyList<string> pool, HeartpickCatalog? catalog)
    {
        int count = 0;
        foreach (var id in pool)
        {
            if (catalog is not null && catalog.TryGetByStableId(id, out var entry))
            {
                if (entry.IsLegacyUnmapped)
                    count++;
            }
            else if (id.StartsWith(HeartpickFormat.LegacyV1Prefix, StringComparison.Ordinal))
            {
                count++;
            }
        }
        return count;
    }

    private static bool TryParseIntList(JsonElement obj, string propertyName, out List<int> list)
    {
        list = [];
        if (!obj.TryGetProperty(propertyName, out var arr))
            return false;
        return TryParseIntArrayElement(arr, out list);
    }

    private static bool TryParseIntArrayElement(JsonElement arr, out List<int> list)
    {
        list = [];
        if (arr.ValueKind != JsonValueKind.Array)
            return false;

        list = new List<int>(arr.GetArrayLength());
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out int v))
                return false;
            list.Add(v);
        }
        return true;
    }

    private static bool TryParseLogKind(string? value, out HeartpickLogKind kind)
    {
        switch (value?.ToLowerInvariant())
        {
            case "best":
                kind = HeartpickLogKind.Best;
                return true;
            case "tie":
                kind = HeartpickLogKind.Tie;
                return true;
            case "skip":
                kind = HeartpickLogKind.Skip;
                return true;
            default:
                kind = default;
                return false;
        }
    }

    private static HeartpickImportResult BuildMismatchResult(
        int? catalogSize,
        List<HeartpickSnapshotRow> snapshotRows,
        List<HeartpickIdentityMismatch> mismatches,
        string errorCode,
        string message)
    {
        var snapshot = new HeartpickReadOnlySnapshot(
            HeartpickFormat.V1,
            catalogSize,
            errorCode,
            message,
            snapshotRows);
        return new HeartpickImportResult(
            Mode: HeartpickImportMode.ReadOnlyIdentityMismatch,
            SourceFormat: HeartpickFormat.V1,
            Round: null,
            ToolState: null,
            Snapshot: snapshot,
            Mismatches: mismatches,
            ErrorCode: errorCode,
            Message: message);
    }

    private static HeartpickImportResult InvalidResult(string format, string errorCode, string message)
        => new(
            Mode: HeartpickImportMode.Invalid,
            SourceFormat: format,
            Round: null,
            ToolState: null,
            Snapshot: null,
            Mismatches: [],
            ErrorCode: errorCode,
            Message: message);
}

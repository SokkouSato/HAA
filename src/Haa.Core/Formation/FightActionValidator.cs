using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Haa.Core.Formation;

public sealed record FightActionValidationResult(bool IsValid, string Error, JsonNode? ParsedNode);

/// <summary>
/// Strictly validates the optional "fight" combat movement script node consumed by AutoCombat (auto_combat.py).
/// Only strictly schema-compliant JSON is accepted:
/// {
///   "pos": { "1": [0, 0], "2": [1, 0], "3": [0, 1], "4": [1, 1] },
///   "action": {
///     "0": { "char": 4, "action": ["U"] },
///     "loop": { "0": { "char": 3, "action": ["S"] } }
///   }
/// }
/// </summary>
public static class FightActionValidator
{
    private static readonly HashSet<string> ValidDirections = new(StringComparer.Ordinal)
    {
        "U", "D", "L", "R", "S",
    };

    private static readonly JsonSerializerOptions PrettyOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public const string DefaultTemplate = """
{
  "pos": {
    "1": [0, 0],
    "2": [1, 0],
    "3": [0, 1],
    "4": [1, 1]
  },
  "action": {
    "0": {
      "char": 4,
      "action": ["U"]
    },
    "loop": {
      "0": {
        "char": 3,
        "action": ["S"]
      }
    }
  }
}
""";

    public static string FormatNode(JsonNode? node)
        => node is null ? "" : node.ToJsonString(PrettyOptions);

    public static FightActionValidationResult Validate(string? rawText)
    {
        var text = (rawText ?? "").Trim();
        if (text.Length == 0)
            return new FightActionValidationResult(true, "", null);

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(text);
        }
        catch (JsonException ex)
        {
            return new FightActionValidationResult(false, $"JSON 语法错误：{ex.Message}", null);
        }

        if (parsed is not JsonObject root)
            return new FightActionValidationResult(false, "根节点必须是 JSON 对象（需包含 pos 与 action）", null);

        foreach (var kv in root)
        {
            if (kv.Key is not ("pos" or "action"))
                return new FightActionValidationResult(false, $"不支持的根节点字段：{kv.Key}（仅允许 pos、action）", null);
        }

        if (root["pos"] is not JsonObject posObj || posObj.Count == 0)
            return new FightActionValidationResult(false, "缺少有效的 pos 坐标对象（键为 \"1\"~\"4\"，值为 [x, y]）", null);

        var definedChars = new HashSet<int>();
        foreach (var kv in posObj)
        {
            if (!int.TryParse(kv.Key, out var slot) || slot is < 1 or > 4)
                return new FightActionValidationResult(false, $"pos 键 \"{kv.Key}\" 无效，仅允许 \"1\"~\"4\"", null);

            if (kv.Value is not JsonArray arr || arr.Count != 2 ||
                arr[0] is not JsonValue vx || !vx.TryGetValue<int>(out var x) ||
                arr[1] is not JsonValue vy || !vy.TryGetValue<int>(out var y))
            {
                return new FightActionValidationResult(false, $"pos[\"{kv.Key}\"] 必须是两个整数坐标 [x, y]", null);
            }

            if (x is < -5 or > 5 || y is < -5 or > 5)
                return new FightActionValidationResult(false, $"pos[\"{kv.Key}\"] 坐标 [{x}, {y}] 超出棋盘范围（-5~5）", null);

            definedChars.Add(slot);
        }

        if (root["action"] is not JsonObject actionObj || actionObj.Count == 0)
            return new FightActionValidationResult(false, "缺少有效的 action 动作对象", null);

        var totalSteps = 0;
        foreach (var kv in actionObj)
        {
            if (string.Equals(kv.Key, "loop", StringComparison.Ordinal))
            {
                if (kv.Value is not JsonObject loopObj)
                    return new FightActionValidationResult(false, "action.loop 必须是对象（键为 \"0\", \"1\"...）", null);

                foreach (var lkv in loopObj)
                {
                    if (!int.TryParse(lkv.Key, out var lIdx) || lIdx < 0)
                        return new FightActionValidationResult(false, $"action.loop 键 \"{lkv.Key}\" 无效，必须是非负整数索引", null);
                    var err = ValidateStep($"action.loop[\"{lkv.Key}\"]", lkv.Value, definedChars);
                    if (err is not null)
                        return new FightActionValidationResult(false, err, null);
                    totalSteps++;
                }
            }
            else if (int.TryParse(kv.Key, out var idx) && idx >= 0)
            {
                var err = ValidateStep($"action[\"{kv.Key}\"]", kv.Value, definedChars);
                if (err is not null)
                    return new FightActionValidationResult(false, err, null);
                totalSteps++;
            }
            else
            {
                return new FightActionValidationResult(false, $"action 键 \"{kv.Key}\" 无效，仅允许非负整数索引或 \"loop\"", null);
            }
        }

        if (totalSteps == 0)
            return new FightActionValidationResult(false, "action 中至少需要 1 条有效动作步骤", null);

        return new FightActionValidationResult(true, "", root);
    }

    private static string? ValidateStep(string path, JsonNode? node, HashSet<int> definedChars)
    {
        if (node is not JsonObject stepObj)
            return $"{path} 必须是对象（包含 char 与 action）";

        foreach (var kv in stepObj)
        {
            if (kv.Key is not ("char" or "action"))
                return $"{path} 包含不支持的字段：{kv.Key}（仅允许 char、action）";
        }

        if (stepObj["char"] is not JsonValue cv || !cv.TryGetValue<int>(out var ch) || ch is < 1 or > 4)
            return $"{path}.char 必须是 1~4 的整数";

        if (!definedChars.Contains(ch))
            return $"{path}.char={ch} 未在 pos 中定义初始坐标";

        if (stepObj["action"] is not JsonArray moves || moves.Count == 0)
            return $"{path}.action 必须是非空方向数组（如 [\"U\", \"L\"]）";

        for (int i = 0; i < moves.Count; i++)
        {
            var mv = moves[i]?.GetValue<string>();
            if (mv is null || !ValidDirections.Contains(mv))
                return $"{path}.action[{i}]=\"{mv}\" 无效，仅允许 \"U\" / \"D\" / \"L\" / \"R\" / \"S\"";
        }

        return null;
    }
}

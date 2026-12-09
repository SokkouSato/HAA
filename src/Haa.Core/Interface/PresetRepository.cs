using System.Text.Json;

namespace Haa.Core.Interface;

/// <summary>
/// Scans built-in (assets/data/auto_combat) and user (data/auto_combat) combat presets as read-only summaries.
/// </summary>
public static class PresetRepository
{
    public static IReadOnlyList<PresetSummary> ListPresets(string appRoot)
    {
        var results = new Dictionary<string, PresetSummary>(StringComparer.OrdinalIgnoreCase);
        var builtInRoot = Path.Combine(appRoot, "assets", "data", "auto_combat");
        var userRoot = Path.Combine(appRoot, "data", "auto_combat");

        ScanDirectory(builtInRoot, isUserCustom: false, results);
        ScanDirectory(userRoot, isUserCustom: true, results);

        return results.Values
            .OrderBy(p => p.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.FileName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void ScanDirectory(string rootDir, bool isUserCustom, Dictionary<string, PresetSummary> target)
    {
        if (!Directory.Exists(rootDir))
            return;

        foreach (var file in Directory.EnumerateFiles(rootDir, "*.json", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(rootDir, file).Replace('\\', '/');
            var category = Path.GetDirectoryName(rel)?.Replace('\\', '/') ?? "";
            var fileName = Path.GetFileName(file);
            var (chars, steps, summary, preview) = SummarizePreset(file);

            target[rel] = new PresetSummary(
                Id: rel,
                RelativePath: rel,
                FileName: fileName,
                Category: string.IsNullOrEmpty(category) ? "根目录" : category,
                FullPath: file,
                IsUserCustom: isUserCustom,
                CharacterCount: chars,
                ActionStepCount: steps,
                SummaryText: summary,
                PreviewJson: preview);
        }
    }

    private static (int Chars, int Steps, string Summary, string Preview) SummarizePreset(string path)
    {
        try
        {
            var raw = File.ReadAllText(path);
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            int charCount = 0;
            int stepCount = 0;

            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("team", out var team))
                {
                    if (team.ValueKind == JsonValueKind.Array) charCount = team.GetArrayLength();
                    else if (team.ValueKind == JsonValueKind.Object)
                        charCount = team.EnumerateObject().Count(p => !string.Equals(p.Name, "community", StringComparison.OrdinalIgnoreCase));
                }
                else if (root.TryGetProperty("formation", out var form) && form.ValueKind == JsonValueKind.Array)
                    charCount = form.GetArrayLength();

                if (root.TryGetProperty("fight", out var fight) && fight.ValueKind == JsonValueKind.Object &&
                    fight.TryGetProperty("action", out var fightActs) && fightActs.ValueKind == JsonValueKind.Object)
                    stepCount = fightActs.EnumerateObject().Count();
                else if (root.TryGetProperty("actions", out var acts) && acts.ValueKind == JsonValueKind.Array)
                    stepCount = acts.GetArrayLength();
                else if (root.TryGetProperty("combat_list", out var cl) && cl.ValueKind == JsonValueKind.Array)
                    stepCount = cl.GetArrayLength();
                else if (root.TryGetProperty("combat", out var cmb) && cmb.ValueKind == JsonValueKind.Object)
                    stepCount = cmb.EnumerateObject().Count();
                else if (root.TryGetProperty("steps", out var st) && st.ValueKind == JsonValueKind.Array)
                    stepCount = st.GetArrayLength();
            }

            var preview = raw.Length > 4000 ? raw[..4000] + "\n..." : raw;
            var metaName = root.ValueKind == JsonValueKind.Object &&
                           root.TryGetProperty("meta", out var meta) &&
                           meta.ValueKind == JsonValueKind.Object &&
                           meta.TryGetProperty("name", out var mn)
                ? mn.GetString()
                : null;
            var summary = !string.IsNullOrWhiteSpace(metaName)
                ? $"{metaName} / 槽位 {charCount}"
                : charCount > 0
                    ? $"槽位 {charCount}" + (stepCount > 0 ? $" / 动作 {stepCount}" : "")
                    : $"步骤 {stepCount}";
            return (charCount, stepCount, summary, preview);
        }
        catch (Exception ex)
        {
            return (0, 0, $"解析失败: {ex.Message}", "");
        }
    }
}

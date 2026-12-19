using System.Text.Json;

namespace Haa.Core.Update;

/// <summary>Verify declared task entries against each locale's layered pipelines before activation.</summary>
public static class ResourceEntryValidator
{
    public static void ValidateDirectory(string assetsRoot)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(assetsRoot, "interface.json")));
        var paths = Directory.EnumerateFiles(assetsRoot, "*.json", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(assetsRoot, f).Replace('\\', '/')).ToArray();
        Validate(doc.RootElement, paths, p => File.OpenRead(Path.Combine(assetsRoot, p)));
    }

    internal static void Validate(JsonElement root, IEnumerable<string> paths, Func<string, Stream> open)
    {
        var entries = new HashSet<string>(StringComparer.Ordinal);
        foreach (var task in root.GetProperty("task").EnumerateArray())
        {
            if (!task.TryGetProperty("entry", out var entry) || entry.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(entry.GetString()))
                throw new InvalidDataException("任务缺少有效的 entry");
            entries.Add(entry.GetString()!);
        }
        if (entries.Count == 0 || root.GetProperty("resource").GetArrayLength() == 0)
            throw new InvalidDataException("资源中没有可用任务或资源目录");
        var cache = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        foreach (var resource in root.GetProperty("resource").EnumerateArray())
        {
            var missing = new HashSet<string>(entries, StringComparer.Ordinal);
            foreach (var item in resource.GetProperty("path").EnumerateArray())
            {
                var folder = (item.GetString() ?? "").Replace('\\', '/').TrimEnd('/') + "/";
                if (folder.StartsWith("./", StringComparison.Ordinal)) folder = folder[2..];
                if (!cache.TryGetValue(folder, out var nodes))
                {
                    nodes = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var path in paths.Where(p =>
                        p.Equals(folder + "pipeline.json", StringComparison.OrdinalIgnoreCase) ||
                        (p.StartsWith(folder + "pipeline/", StringComparison.OrdinalIgnoreCase) &&
                         p.EndsWith(".json", StringComparison.OrdinalIgnoreCase))))
                    {
                        try
                        {
                            using var stream = open(path);
                            using var reader = new StreamReader(stream);
                            using var pipeline = JsonDocument.Parse(reader.ReadToEnd(), options);
                            if (pipeline.RootElement.ValueKind != JsonValueKind.Object)
                                throw new InvalidDataException($"无效管线文件 {path}");
                            foreach (var node in pipeline.RootElement.EnumerateObject())
                                if (node.Value.ValueKind == JsonValueKind.Object) nodes.Add(node.Name);
                        }
                        catch (JsonException ex) { throw new InvalidDataException($"管线解析失败 {path}", ex); }
                    }
                    cache.Add(folder, nodes);
                }
                missing.ExceptWith(nodes);
            }
            if (missing.Count != 0)
                throw new InvalidDataException($"资源管线缺少任务入口 {string.Join(", ", missing)}");
        }
    }
}

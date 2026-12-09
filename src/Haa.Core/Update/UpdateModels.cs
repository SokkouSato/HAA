using System.Text.Json.Serialization;

namespace Haa.Core.Update;

public sealed class UpdateManifest
{
    [JsonPropertyName("version")]
    public string Version { get; set; } = "";

    [JsonPropertyName("channel")]
    public string Channel { get; set; } = "stable";

    [JsonPropertyName("notes")]
    public string Notes { get; set; } = "";

    [JsonPropertyName("assets")]
    public List<UpdateAsset> Assets { get; set; } = [];
}

public sealed class UpdateAsset
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("url")]
    public string Url { get; set; } = "";

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = "";

    [JsonPropertyName("size")]
    public long Size { get; set; }

    [JsonPropertyName("type")]
    public string Type { get; set; } = "full";

    [JsonPropertyName("from")]
    public string From { get; set; } = "";
}

public sealed record UpdateCheckResult(
    bool HasUpdate,
    string CurrentVersion,
    string LatestVersion,
    string Channel,
    UpdateAsset? SelectedAsset,
    string Notes,
    string Message);

public sealed class PendingUpdateRecord
{
    [JsonPropertyName("targetVersion")]
    public string TargetVersion { get; set; } = "";

    [JsonPropertyName("packagePath")]
    public string PackagePath { get; set; } = "";

    [JsonPropertyName("packageType")]
    public string PackageType { get; set; } = "full";

    [JsonPropertyName("createdAt")]
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
}

public sealed record PackageIntegrityResult(
    bool IsApplicable,
    IReadOnlyList<string> MissingFiles,
    string ManifestPath)
{
    public bool IsValid => !IsApplicable || MissingFiles.Count == 0;

    public string BuildMessage()
    {
        if (IsValid) return "文件完整性校验通过。";
        var preview = MissingFiles.Take(8).ToList();
        var more = MissingFiles.Count > 8 ? $"\n... 以及其余 {MissingFiles.Count - 8} 项" : "";
        return "检测到便携包文件缺失或异常：\n- " + string.Join("\n- ", preview) + more;
    }
}

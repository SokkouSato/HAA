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

    [JsonPropertyName("resourceVersion")]
    public string ResourceVersion { get; set; } = "";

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

    [JsonPropertyName("resourceVersion")]
    public string ResourceVersion { get; set; } = "";

    [JsonIgnore]
    public bool ChecksumManifestMissing { get; set; }

    [JsonIgnore]
    public string ChecksumManifestError { get; set; } = "";

    [JsonIgnore]
    public string SourceReleaseTag { get; set; } = "";
}

public sealed record UpdateCheckResult(
    bool HasUpdate,
    string CurrentVersion,
    string LatestVersion,
    string Channel,
    UpdateAsset? SelectedAsset,
    string Notes,
    string Message);

public sealed record CombinedUpdateCheckResult(
    UpdateCheckResult Software,
    UpdateCheckResult Resource,
    bool ResourceCoveredBySoftwareFullPackage,
    long SavedResourceBytes = 0,
    string ResourceSkipReason = "");

public enum UpdateVerificationErrorCode
{
    MissingChecksumManifest,
    MissingAssetDigest,
    InvalidDigestFormat,
    DigestMismatch,
    SizeMismatch,
}

public sealed class UpdateVerificationException : Exception
{
    public UpdateVerificationErrorCode ErrorCode { get; }
    public string AssetName { get; }
    public string? ExpectedSha256 { get; }
    public string? ActualSha256 { get; }

    public UpdateVerificationException(
        UpdateVerificationErrorCode errorCode,
        string assetName,
        string message,
        string? expectedSha256 = null,
        string? actualSha256 = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
        AssetName = assetName;
        ExpectedSha256 = expectedSha256;
        ActualSha256 = actualSha256;
    }
}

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

public sealed record PendingUpdateRegistrationResult(
    bool Registered,
    PendingUpdateRecord ActiveRecord,
    PendingUpdateRecord? ReplacedRecord,
    string Reason);

public sealed record UpdaterCapabilities(
    bool Available,
    string Version,
    IReadOnlyList<string> PackageTypes,
    bool SupportsTransactionalResource)
{
    public static UpdaterCapabilities Unavailable { get; } = new(false, "", [], false);

    public bool SupportsPackageType(string packageType) =>
        PackageTypes.Any(t => string.Equals(t, packageType, StringComparison.OrdinalIgnoreCase));
}

public enum ResourceUpdateApplyMode
{
    StagedForRestart,
    SkippedHigherPrecedencePending,
    BlockedUpdaterUpgradeRequired,
}

public sealed record ResourceUpdateResult(
    ResourceUpdateApplyMode Mode,
    string TargetVersion,
    PendingUpdateRecord? PendingRecord,
    string Message)
{
    public bool RequiresRestart =>
        Mode is ResourceUpdateApplyMode.StagedForRestart or ResourceUpdateApplyMode.SkippedHigherPrecedencePending;
}

public sealed class UnconfirmedResourceUpdateRecord
{
    [JsonPropertyName("inProgress")]
    public bool InProgress { get; set; }

    [JsonPropertyName("backupDir")]
    public string BackupDir { get; set; } = "";

    [JsonPropertyName("targetVersion")]
    public string TargetVersion { get; set; } = "";

    [JsonPropertyName("previousVersion")]
    public string PreviousVersion { get; set; } = "";

    [JsonPropertyName("createdPaths")]
    public List<string> CreatedPaths { get; set; } = [];

    [JsonPropertyName("createdDirs")]
    public List<string> CreatedDirs { get; set; } = [];

    [JsonPropertyName("replacedPaths")]
    public List<string> ReplacedPaths { get; set; } = [];

    [JsonPropertyName("deletedPaths")]
    public List<string> DeletedPaths { get; set; } = [];

    [JsonPropertyName("hadFilelist")]
    public bool HadFilelist { get; set; }

    [JsonPropertyName("appliedAtUtc")]
    public DateTimeOffset AppliedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed record DeferredResourceHotfixHint(
    [property: JsonPropertyName("resourceVersion")] string ResourceVersion,
    [property: JsonPropertyName("targetSoftwareVersion")] string TargetSoftwareVersion,
    [property: JsonPropertyName("notedAtUtc")] DateTimeOffset NotedAtUtc,
    [property: JsonPropertyName("releaseNotesSummary")] string ReleaseNotesSummary = "");

public sealed record ResourceRollbackResult(
    bool RolledBack,
    string TargetVersion,
    string PreviousVersion,
    string Message);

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

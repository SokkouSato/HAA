using System.Text.Json;

namespace Haa.Core.Update;

/// <summary>
/// Manages atomic config/update-pending.json and update/pending-update-{failure,success}.txt result markers.
/// </summary>
public sealed class PendingUpdateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _rootDirectory;
    public string PendingFilePath { get; }
    public string SuccessMarkerPath { get; }
    public string FailureMarkerPath { get; }

    public PendingUpdateStore(string rootDirectory)
    {
        _rootDirectory = Path.GetFullPath(rootDirectory);
        PendingFilePath = Path.Combine(_rootDirectory, "config", "update-pending.json");
        var updateDir = Path.Combine(_rootDirectory, "update");
        SuccessMarkerPath = Path.Combine(updateDir, "pending-update-success.txt");
        FailureMarkerPath = Path.Combine(updateDir, "pending-update-failure.txt");
    }

    public PendingUpdateRecord? Read()
    {
        if (!File.Exists(PendingFilePath))
            return null;

        try
        {
            var record = JsonSerializer.Deserialize<PendingUpdateRecord>(File.ReadAllText(PendingFilePath), JsonOptions);
            if (record is null || string.IsNullOrWhiteSpace(record.PackagePath))
                return null;
            return record;
        }
        catch
        {
            return null;
        }
    }

    public PendingUpdateRecord Register(string targetVersion, string packagePath, string packageType)
    {
        var fullPath = Path.GetFullPath(packagePath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException($"更新包不存在：{fullPath}", fullPath);

        var record = new PendingUpdateRecord
        {
            TargetVersion = targetVersion,
            PackagePath = fullPath,
            PackageType = string.IsNullOrWhiteSpace(packageType) ? "full" : packageType.Trim().ToLowerInvariant(),
            CreatedAt = DateTimeOffset.Now
        };

        var dir = Path.GetDirectoryName(PendingFilePath)!;
        Directory.CreateDirectory(dir);
        var tmp = PendingFilePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(record, JsonOptions));
        File.Move(tmp, PendingFilePath, overwrite: true);
        return record;
    }

    public void Clear()
    {
        try
        {
            if (File.Exists(PendingFilePath))
                File.Delete(PendingFilePath);
        }
        catch { }
    }

    public string ConsumeResult()
    {
        try
        {
            if (File.Exists(FailureMarkerPath))
            {
                var msg = File.ReadAllText(FailureMarkerPath).Trim();
                File.Delete(FailureMarkerPath);
                return "上次更新失败：" + msg;
            }

            if (File.Exists(SuccessMarkerPath))
            {
                var msg = File.ReadAllText(SuccessMarkerPath).Trim();
                File.Delete(SuccessMarkerPath);
                return "更新完成：" + msg;
            }

            return "";
        }
        catch (Exception ex)
        {
            return "无法读取上次更新结果：" + ex.Message;
        }
    }
}

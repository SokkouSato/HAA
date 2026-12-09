namespace Haa.Core.Runner;

public sealed record DebugCleanupReport(int DeletedFiles, long FreedBytes);

/// <summary>
/// Cleans expired screenshots and log artifacts under debug/ according to retention days and max image cap.
/// </summary>
public static class DebugCleanupService
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".webp"
    };

    private static readonly HashSet<string> LogExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".log", ".txt", ".zip"
    };

    public static DebugCleanupReport Clean(
        string debugDirectory,
        int retentionDays = 1,
        int maxImages = 200,
        DateTime? nowUtc = null)
    {
        if (string.IsNullOrWhiteSpace(debugDirectory) || !Directory.Exists(debugDirectory))
            return new DebugCleanupReport(0, 0);

        var now = nowUtc ?? DateTime.UtcNow;
        var cutoff = now - TimeSpan.FromDays(Math.Max(0, retentionDays));
        int deleted = 0;
        long freed = 0;

        var survivingImages = new List<FileInfo>();

        foreach (var path in Directory.EnumerateFiles(debugDirectory, "*", SearchOption.AllDirectories))
        {
            FileInfo info;
            try
            {
                info = new FileInfo(path);
                if (!info.Exists) continue;
            }
            catch
            {
                continue;
            }

            var ext = info.Extension;
            var isImage = ImageExtensions.Contains(ext);
            var isLog = LogExtensions.Contains(ext);
            if (!isImage && !isLog)
                continue;

            // Keep today's active logs (gui.log / maafw.log / backend_today.log) when written recently.
            if (info.LastWriteTimeUtc < cutoff)
            {
                if (TryDelete(info, out var size))
                {
                    deleted++;
                    freed += size;
                }
            }
            else if (isImage)
            {
                survivingImages.Add(info);
            }
        }

        if (maxImages >= 0 && survivingImages.Count > maxImages)
        {
            foreach (var old in survivingImages
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(maxImages))
            {
                if (TryDelete(old, out var size))
                {
                    deleted++;
                    freed += size;
                }
            }
        }

        return new DebugCleanupReport(deleted, freed);
    }

    private static bool TryDelete(FileInfo file, out long size)
    {
        size = 0;
        try
        {
            size = file.Length;
            file.Delete();
            return true;
        }
        catch
        {
            return false;
        }
    }
}

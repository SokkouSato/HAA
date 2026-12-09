using System.Security.Cryptography;
using System.Text;

namespace Haa.Core.Update;

public sealed record AnnouncementSection(string Title, bool IsNew, string MarkdownBody);

public sealed record AnnouncementDocument(
    string AnnouncementKey,
    string RawMarkdown,
    IReadOnlyList<AnnouncementSection> Sections);

/// <summary>
/// Loads and parses MAA-style structured Markdown announcements from assets/announcement.md.
/// Computes a stable version+content key so announcements automatically re-appear after updates.
/// </summary>
public static class AnnouncementLoader
{
    public const string DefaultRelativePath = "assets/announcement.md";

    public static AnnouncementDocument? Load(string appRoot, string hostVersion)
    {
        if (string.IsNullOrWhiteSpace(appRoot))
            return null;

        var path = Path.Combine(appRoot, "assets", "announcement.md");
        if (!File.Exists(path))
            return null;

        var raw = File.ReadAllText(path, Encoding.UTF8).Replace("\r\n", "\n").Trim();
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        return Parse(raw, hostVersion);
    }

    public static AnnouncementDocument Parse(string rawMarkdown, string hostVersion)
    {
        var normalized = (rawMarkdown ?? "").Replace("\r\n", "\n").Trim();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..12].ToLowerInvariant();
        var key = $"{(hostVersion ?? "0.0.0").Trim()}:{hash}";

        var sections = new List<AnnouncementSection>();
        var parsedChunks = new List<AnnouncementSection>();

        var lines = normalized.Split('\n');
        string? currentTitle = null;
        bool currentIsNew = false;
        var currentBody = new List<string>();
        var preamble = new List<string>();

        void FlushCurrent()
        {
            if (currentTitle is null) return;
            var body = string.Join("\n", currentBody).Trim();
            parsedChunks.Add(new AnnouncementSection(currentTitle, currentIsNew, $"### {currentTitle}\n\n{body}"));
            currentBody.Clear();
        }

        foreach (var line in lines)
        {
            if (line.StartsWith("### ", StringComparison.Ordinal))
            {
                FlushCurrent();
                var rawTitle = line[4..].Trim();
                currentIsNew = rawTitle.Contains("(NEW!!!)", StringComparison.OrdinalIgnoreCase)
                            || rawTitle.Contains("(NEW)", StringComparison.OrdinalIgnoreCase);
                currentTitle = rawTitle
                    .Replace("(NEW!!!)", "", StringComparison.OrdinalIgnoreCase)
                    .Replace("(NEW)", "", StringComparison.OrdinalIgnoreCase)
                    .Trim();
            }
            else if (currentTitle is null)
            {
                preamble.Add(line);
            }
            else
            {
                currentBody.Add(line);
            }
        }
        FlushCurrent();

        var cleanedFull = normalized
            .Replace("(NEW!!!)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("(NEW)", "", StringComparison.OrdinalIgnoreCase);

        sections.Add(new AnnouncementSection("全部公告", parsedChunks.Any(s => s.IsNew), cleanedFull));
        foreach (var chunk in parsedChunks)
            sections.Add(chunk);

        return new AnnouncementDocument(key, cleanedFull, sections);
    }
}

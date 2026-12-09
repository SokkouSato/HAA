using System.Reflection;

namespace Haa.Core;

public static class HaaCoreInfo
{
    public const string ProductName = "HAA";
    public static string ArchitectureVersion { get; } = ReadArchitectureVersion();

    public static string BuildCommit { get; } = ReadBuildCommit();

    private static string ReadArchitectureVersion()
    {
        try
        {
            var info = typeof(HaaCoreInfo).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                .InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                var plusIdx = info.IndexOf('+');
                var ver = (plusIdx >= 0 ? info[..plusIdx] : info).Trim();
                if (!string.IsNullOrEmpty(ver))
                    return ver;
            }
        }
        catch
        {
        }
        return "2.1.0-canary.1";
    }

    private static string ReadBuildCommit()
    {
        try
        {
            var info = typeof(HaaCoreInfo).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                .InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                var plusIdx = info.IndexOf('+');
                if (plusIdx >= 0 && plusIdx + 1 < info.Length)
                {
                    var rev = info[(plusIdx + 1)..].Trim();
                    if (rev.Length > 7) rev = rev[..7];
                    if (rev.Length > 0 && rev.All(char.IsLetterOrDigit))
                        return rev;
                }
            }
        }
        catch
        {
        }
        return "";
    }
}

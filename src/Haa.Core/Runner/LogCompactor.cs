using System.Text.RegularExpressions;

using Haa.Core.Maa;

namespace Haa.Core.Runner;

public enum LogLevel
{
    Debug,
    Info,
    Success,
    Warning,
    Error
}

public sealed record HaaLogEntry(
    DateTime Timestamp,
    LogLevel Level,
    string Source,
    string Message,
    int RepeatCount = 1,
    bool IsSectionDivider = false,
    string? DurationText = null,
    MaaImageFrame? Thumbnail = null);

/// <summary>
/// Strips ANSI escape codes, parses Agent/MaaFramework log lines, and compacts repetitive lines.
/// </summary>
public sealed partial class LogCompactor
{
    private readonly object _sync = new();
    private string? _lastMessage;
    private LogLevel _lastLevel;
    private int _repeatCount;

    [GeneratedRegex(@"\x1b\[[0-9;]*[A-Za-z]", RegexOptions.Compiled)]
    private static partial Regex AnsiRegex();

    [GeneratedRegex(@"^\d{2}:\d{2}:\d{2}(?:\.\d{3})?\s*\|\s*(?<lvl>[A-Z]+)\s*\|\s*(?<msg>.*)$", RegexOptions.Compiled)]
    private static partial Regex AgentLineRegex();

    public static string StripAnsi(string input)
    {
        if (string.IsNullOrEmpty(input)) return "";
        return input.Contains('\x1b') ? AnsiRegex().Replace(input, "") : input;
    }

    public HaaLogEntry? IngestRawLine(string rawLine, string source = "Agent", LogLevel defaultLevel = LogLevel.Info)
    {
        var clean = StripAnsi(rawLine).Trim();
        if (string.IsNullOrEmpty(clean))
            return null;

        var level = defaultLevel;
        var message = clean;

        var m = AgentLineRegex().Match(clean);
        if (m.Success)
        {
            level = ParseLevel(m.Groups["lvl"].Value, defaultLevel);
            message = m.Groups["msg"].Value.Trim();
        }
        else if (clean.Contains("[ERR]", StringComparison.OrdinalIgnoreCase) ||
                 clean.StartsWith("ERROR", StringComparison.OrdinalIgnoreCase) ||
                 clean.Contains("Traceback (most recent call last)", StringComparison.Ordinal))
        {
            level = LogLevel.Error;
        }
        else if (clean.Contains("[WRN]", StringComparison.OrdinalIgnoreCase) ||
                 clean.StartsWith("WARN", StringComparison.OrdinalIgnoreCase))
        {
            level = LogLevel.Warning;
        }

        // Skip noisy low-value debug trace lines from UI stream unless elevated.
        if (level == LogLevel.Debug && source == "Agent")
            return null;

        lock (_sync)
        {
            if (string.Equals(_lastMessage, message, StringComparison.Ordinal) && _lastLevel == level)
            {
                _repeatCount++;
                // Emit compacted updates at power-of-two / milestone counts to prevent log flood.
                if (_repeatCount <= 3 || _repeatCount % 10 == 0)
                    return new HaaLogEntry(DateTime.Now, level, source, $"{message} (×{_repeatCount})", _repeatCount);
                return null;
            }

            _lastMessage = message;
            _lastLevel = level;
            _repeatCount = 1;
            return new HaaLogEntry(DateTime.Now, level, source, message, 1);
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            _lastMessage = null;
            _repeatCount = 0;
        }
    }

    private static LogLevel ParseLevel(string token, LogLevel fallback) =>
        token.Trim().ToUpperInvariant() switch
        {
            "DEBUG" or "TRACE" => LogLevel.Debug,
            "INFO" => LogLevel.Info,
            "OK" or "SUCC" or "SUCCE" or "SUCCESS" => LogLevel.Success,
            "WARN" or "WARNI" or "WARNING" => LogLevel.Warning,
            "ERR" or "ERROR" or "CRIT" or "CRITI" or "CRITICAL" => LogLevel.Error,
            _ => fallback
        };
}

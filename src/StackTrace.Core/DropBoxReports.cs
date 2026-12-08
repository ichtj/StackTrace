using System.Globalization;
using System.Text.RegularExpressions;

namespace StackTrace.Core;

internal static class DropBoxReports
{
    public const int ProbeLines = 512;
    public const int LeadingLines = 4;
    private const int HeaderLines = 32;
    private const string ProcessName = @"[a-z0-9_][a-z0-9_.]*(?::[a-z0-9_.]+)?";
    private static readonly Regex NameTag = Pattern(@"\A(?:data|system)_app_(?<kind>anr|crash)(?:@[0-9]+)?(?:\.txt)?(?:\.gz)?\z");
    private static readonly Regex ProcessHeader = Pattern(@"\AProcess:[ \t]*(?<target>" + ProcessName + @")[ \t]*\z");
    private static readonly Regex HeaderKey = Pattern(@"\A[a-z][a-z0-9-]*\z");
    private static readonly Regex Fingerprint = Pattern(@"\A[^/\s]+/[^/\s]+/[^:/\s]+:[^/\s]+/[^/\s]+/[^:\s]+:[^/\s]+/[^\s]+\z");
    private static readonly Regex AnrReason = Pattern(@"\A(?:input dispatching timed out\b|executing service\s+\S|broadcast of Intent\b|broadcast (?:delivery|execution) timed out\b|content ?provider not responding\b|timeout (?:publishing|waiting for) (?:a )?(?:content ?)?provider\b)");
    private static readonly Regex TraceStart = Pattern(@"\A----- pid +(?<pid>[0-9]+) at .+ -----\z");
    private static readonly Regex Fatal = Pattern(@"\A(?:FATAL EXCEPTION:[ \t]*\S|Fatal signal [0-9]+\b)");
    private static readonly Regex ExceptionType = Pattern(@"\A(?:[a-z_$][a-z0-9_$]*\.)*(?:[a-z_$][a-z0-9_$]*)?(?:Exception|Error|Throwable)(?::|\z)");
    private static readonly Regex StackFrame = Pattern(@"\Aat [a-z0-9_.$<>/-]+\([^()]+\)\z");

    public static bool StartsWithHeader(string text) => ProcessHeader.IsMatch(text);

    public static Finding? Match(string sourceName, IReadOnlyList<LogLine> lines)
    {
        var processLine = lines[0];
        var process = ProcessHeader.Match(processLine.Text);
        if (!process.Success) return null;
        var target = process.Groups["target"].Value;
        var tag = NameTag.Match(sourceName[(sourceName.LastIndexOfAny(['/', '\\']) + 1)..]).Groups["kind"].Value;
        var taggedAnr = tag.Equals("anr", StringComparison.OrdinalIgnoreCase);
        var taggedCrash = tag.Equals("crash", StringComparison.OrdinalIgnoreCase);
        var tagged = taggedAnr || taggedCrash;

        LogLine? reason = null;
        int? pid = null;
        var hasUid = false;
        var hasPackage = false;
        var hasBuild = false;
        var index = 1;
        for (; index < lines.Count && index < HeaderLines; index++)
        {
            var line = lines[index];
            var text = line.Text;
            if (ExceptionType.IsMatch(text)) break;
            var separator = text.IndexOf(':');
            if (separator < 1 || !HeaderKey.IsMatch(text.AsSpan(0, separator))) break;
            var name = text.AsSpan(0, separator);
            var value = text.AsSpan(separator + 1).Trim();
            if (name.Equals("PID", StringComparison.OrdinalIgnoreCase)) pid ??= ParsePid(value);
            else if (name.Equals("UID", StringComparison.OrdinalIgnoreCase)) hasUid |= TryNumber(value, out _);
            else if (name.Equals("Package", StringComparison.OrdinalIgnoreCase))
            {
                var split = value.IndexOfAny(' ', '\t');
                var package = split < 0 ? value : value[..split];
                var suffix = target.IndexOf(':');
                hasPackage |= package.Equals(suffix < 0 ? target.AsSpan() : target.AsSpan(0, suffix), StringComparison.Ordinal);
            }
            else if (name.Equals("Build", StringComparison.OrdinalIgnoreCase)) hasBuild |= Fingerprint.IsMatch(value);
            else if ((name.Equals("Subject", StringComparison.OrdinalIgnoreCase) || name.Equals("Reason", StringComparison.OrdinalIgnoreCase)) && AnrReason.IsMatch(value))
                reason ??= line;
        }

        var tracePid = reason is not null && !taggedCrash && (!tagged || pid is null) ? FindTracePid(lines, index, target, pid) : null;
        var hasAndroidHeader = hasBuild || (hasUid && hasPackage);
        var anr = !taggedCrash && reason is not null && (taggedAnr || (hasAndroidHeader && tracePid is not null));
        var crash = !taggedAnr && (taggedCrash || hasAndroidHeader) ? FindCrash(lines, index) : null;
        if (anr == (crash is not null)) return null;

        var rule = RuleCatalog.Get(anr ? "anr" : "process");
        return new Finding(Guid.NewGuid(), rule.Id, rule.Title, rule.Severity, target, processLine, anr ? reason! : crash!) { ProcessId = pid ?? tracePid };
    }

    private static int? FindTracePid(IReadOnlyList<LogLine> lines, int start, string target, int? headerPid)
    {
        int? tracePid = null;
        for (var index = start; index < lines.Count; index++)
        {
            var text = lines[index].Text.Trim();
            if (text.StartsWith("-----", StringComparison.Ordinal)) tracePid = ParsePid(TraceStart.Match(text).Groups["pid"].ValueSpan);
            else if (tracePid is { } pid && (headerPid is null || pid == headerPid) &&
                text.StartsWith("Cmd line:", StringComparison.OrdinalIgnoreCase) && text.AsSpan(9).Trim().SequenceEqual(target)) return pid;
        }
        return null;
    }

    private static LogLine? FindCrash(IReadOnlyList<LogLine> lines, int start)
    {
        var index = NextText(start);
        if (index >= lines.Count) return null;
        var evidence = lines[index];
        var hasFatal = Fatal.IsMatch(evidence.Text);
        if (hasFatal)
        {
            index = NextText(index + 1);
            if (index < lines.Count && lines[index].Text.StartsWith("Process:", StringComparison.OrdinalIgnoreCase)) index = NextText(index + 1);
        }
        if (index < lines.Count && ExceptionType.IsMatch(lines[index].Text))
        {
            var frame = NextText(index + 1);
            if (frame < lines.Count && StackFrame.IsMatch(lines[frame].Text.Trim())) return lines[index];
        }
        return hasFatal ? evidence : null;

        int NextText(int candidate)
        {
            while (candidate < lines.Count && string.IsNullOrWhiteSpace(lines[candidate].Text)) candidate++;
            return candidate;
        }
    }

    private static bool TryNumber(ReadOnlySpan<char> value, out int result) => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out result);
    private static int? ParsePid(ReadOnlySpan<char> value) => TryNumber(value, out var result) && result > 0 ? result : null;
    private static Regex Pattern(string expression) => new(expression, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
}

using System.Globalization;
using System.Text.RegularExpressions;

namespace StackTrace.Core;

public enum LogScope { Serial, Logcat, Directed }
public enum Severity { Warning, High }
public enum Verdict { Unreviewed, Confirmed, FalsePositive, Uncertain }

public sealed record RawLocation(string Path, long Offset);
public sealed record LogLine(long Number, DateTimeOffset Time, string Text, bool Backfill = false, RawLocation? Raw = null);

public sealed record Rule(string Id, string Title, Severity Severity, string Trigger, string Exclusion,
    string Example, string Explanation, string NextStep, bool SerialDefault = true, bool LogcatDefault = true);

public sealed record Finding(Guid Id, string RuleId, string Title, Severity Severity, string Target,
    LogLine First, LogLine Latest, int Count = 1)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? ProcessId { get; init; }
}

public static class RuleCatalog
{
    public static IReadOnlyList<Rule> All { get; } = [
        new("panic", "系统崩溃", Severity.High, "内核明确打印 Kernel panic - not syncing。", "普通警告、Oops 或静默不等同于 panic。",
            "Kernel panic - not syncing: VFS: Unable to mount root fs", "内核主动停止；仅这条日志不能定位最初原因。", "向前检查第一处内核错误与调用栈；下次启动后检查 pstore。"),
        new("process", "进程崩溃", Severity.High, "出现 Android 的 FATAL EXCEPTION 或 Fatal signal；定向分析也识别经正文验证的 DropBox 崩溃报告。", "不把进程退出判成整机崩溃。",
            "FATAL EXCEPTION: main\nProcess: demo.app, PID: 521", "检测到进程级致命异常；异常栈还需要结合上下文。", "检查进程名、异常栈顶、Caused by 或墓碑文件。", SerialDefault: false),
        new("anr", "应用无响应（ANR）", Severity.High, "Android 明确记录 ActivityManager 的 ANR in 或系统事件 am_anr；定向分析也识别经正文验证的 DropBox ANR 报告。", "普通超时和应用日志中引用的 ANR 文本不触发；无响应不等于进程崩溃。",
            "ActivityManager: ANR in demo.app\nam_anr: [0,521,demo.app,0,Input dispatching timed out]", "系统判定应用未及时响应；输入、服务或广播超时是现象，不等于已经定位根因。", "核对 ANR 原因和对应进程的主线程栈，检查阻塞调用、锁等待或 Binder 调用。", SerialDefault: false),
        new("start", "启动失败", Severity.High, "关键分区明确挂载失败，或配置的关键服务/驱动明确启动失败。", "忽略临时探测、安排重试的提示；观察期内明确恢复则不报告。",
            "init: Failed to mount /data", "关键启动步骤失败，在观察范围内没看到对应的恢复证据。", "检查相关设备节点、分区状态或服务依赖，并向后查是否恢复。"),
        new("watchdog", "异常重启", Severity.High, "启动原因、复位原因或明确重启指令指向 watchdog。", "普通 watchdog 提示、静默或新开机行不算异常重启。",
            "androidboot.bootreason=watchdog", "本行给出了看门狗重启依据，不代表已经知道卡住的模块。", "对照上一次启动末尾、pstore 和 watchdog 记录。"),
        new("io", "存储读写异常", Severity.Warning, "出现可定位的块设备 I/O 错误或文件系统错误。", "仅出现设备名或一次成功恢复的普通重试提示不触发。",
            "Buffer I/O error on dev mmcblk0, logical block 42", "指定存储对象报告 I/O 异常，尚不能确认是否硬件损坏。", "核对同一设备的供电、总线、文件系统与后续重试情况。")
    ];

    public static Rule Get(string id) => All.First(rule => rule.Id == id);
}

public sealed class RuleOptions
{
    public Dictionary<string, bool> Serial { get; set; } = [];
    public Dictionary<string, bool> Logcat { get; set; } = [];
    public Dictionary<string, bool> Directed { get; set; } = [];
    public string CriticalTargets { get; set; } = "";
    public int RepeatSeconds { get; set; } = 30;

    public bool Enabled(Rule rule, LogScope scope) => scope switch
    {
        LogScope.Serial => Serial.GetValueOrDefault(rule.Id, rule.SerialDefault),
        LogScope.Logcat => Logcat.GetValueOrDefault(rule.Id, rule.LogcatDefault),
        _ => Directed.GetValueOrDefault(rule.Id, true)
    };
}

public sealed class RuleEngine(RuleOptions options, LogScope scope, bool realtime)
{
    private const string Mount = @"(?:['""`])?(?<target>/(?:data|system_ext|system|vendor|metadata|product|odm))(?![\w/-])";
    private const string ObjectName = @"['""`]?(?<target>[\w./@:-]+)";
    private static readonly TimeSpan MatchLimit = TimeSpan.FromMilliseconds(60);
    private static Regex Pattern(string expression) => new(expression, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchLimit);
    private static readonly Regex Panic = Pattern(@"\bKernel panic\s*-\s*not syncing\b");
    private static readonly Regex Java = Pattern(@"\bFATAL EXCEPTION\s*:");
    private static readonly Regex Process = Pattern(@"\bProcess:\s*(?<target>[\w.:-]+)\s*,\s*PID:");
    private static readonly Regex Native = Pattern(@"\bFatal signal\s+\d+");
    private static readonly Regex NativeName = Pattern(@"\bin\s+(?:tid|pid)\s+\d+\s+\((?<target>[^)]+)\)");
    private static readonly Regex NativeProcess = Pattern(@"\bin\s+pid\s+\d+\s+\((?<target>[^)]+)\)");
    private const string AndroidProcess = @"(?<target>[a-z0-9_][a-z0-9_.]*(?::[a-z0-9_.]+)?)";
    private const int AnrPairSeconds = 15;
    private static readonly Regex AnrSummary = Pattern(@"(?:^\s*|\bActivityManager\s*:\s*)ANR in\s+" + AndroidProcess + @"(?=\s|\(|:|$)");
    private static readonly Regex AnrEvent = Pattern(@"(?:^|\s)am_anr\s*:\s*\[\s*\d+\s*,\s*\d+\s*,\s*" + AndroidProcess + @"\s*,");
    private static readonly Regex AndroidTimestamp = Pattern(@"^\s*(?:[^\t\r\n]+\t\d+\t(?:补读\t)?\s*)?(?:(?<epoch>\d{10}\.\d{3,9})|(?<threadtime>\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3,7}))\s");
    private static readonly Regex MountFailure = Pattern(@"\b(?:failed to mount|cannot mount|unable to mount|error mounting)\s+" + Mount + @"|\bmount(?:ing)?\s+" + Mount + @"[^\r\n]{0,45}\bfailed\b");
    private static readonly Regex MountRecovery = Pattern(@"\b(?:successfully mounted|mounted)\s+" + Mount + @"|\bmount(?:ing)?\s+" + Mount + @"[^\r\n]{0,45}\b(?:succeeded|successful|success)\b");
    private static readonly Regex StartFailure = Pattern(@"\b(?:failed to (?:start|initialize|init)|cannot (?:start|initialize))\s+(?:critical\s+)?(?:service|driver)\s+" + ObjectName);
    private static readonly Regex StartRecovery = Pattern(@"\b(?:started|initialized)\s+(?:service|driver)\s+" + ObjectName + @"|\b(?:service|driver)\s+" + ObjectName + @"['""`]?\s+(?:is running|started successfully|initialized successfully)\b");
    private static readonly Regex Retry = Pattern(@"\b(?:retry(?:ing)?|will retry|probe deferred|attempt \d+ of)\b");
    private static readonly Regex Watchdog = Pattern(@"(?:\b(?:androidboot\.)?bootreason\s*=\s*|\b(?:last\s+)?(?:reset|reboot|boot)\s+(?:cause|reason)\s*[:=]\s*|\brestarting system with command\s+['""`])(?:['""`])?(?<target>(?:watchdog|wdt)[\w,.-]*)\b");
    private static readonly Regex Io = Pattern(@"\bI/O error\b[^\r\n]{0,90}\b(?:on dev(?:ice)?|dev(?:ice)?|reading|writing)\s+" + ObjectName + @"|\b(?:EXT[234]|F2FS|BTRFS|XFS)(?:-fs)?\s+(?:error|\(device\s+[^)]+\):\s*error)[^\r\n]{0,85}\b(?:device|dev)\s+" + ObjectName);
    private static readonly Regex FileSystem = Pattern(@"\b(?:EXT[234]|F2FS|BTRFS|XFS)(?:-fs)?\s*\(\s*(?:(?:dev|device)\s+)?(?<target>[\w./:-]+)\s*\)\s*:\s*(?:error|corruption)\b");
    private readonly Dictionary<string, Finding> recent = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PendingAnr> pendingAnrs = [];
    private readonly Dictionary<string, LogLine> pendingStarts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> critical = new(options.CriticalTargets.Split([',', '，', ';', ' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
    private LogLine? pendingJava;

    public IReadOnlyList<Finding> Push(LogLine line)
    {
        List<Finding> result = [];
        if (options.Enabled(RuleCatalog.Get("start"), scope))
        {
            var recovered = Target(MountRecovery, line.Text) ?? Target(StartRecovery, line.Text);
            if (recovered is not null && !IsEnabledWord(Retry, line.Text)) pendingStarts.Remove(recovered);
        }
        CollectExpired(result, line.Time, line.Number, false);

        if (Enabled("panic") && IsEnabledWord(Panic, line.Text)) result.Add(Record("panic", "内核", line));
        if (Enabled("process"))
        {
            var process = Target(Process, line.Text);
            if (process is not null && pendingJava is { } initial)
            {
                result.Add(Record("process", process, initial, line));
                pendingJava = null;
            }
            if (IsEnabledWord(Java, line.Text))
            {
                if (pendingJava is { } previous) result.Add(Record("process", "", previous));
                pendingJava = line;
            }
            if (IsEnabledWord(Native, line.Text))
                result.Add(Record("process", Target(NativeProcess, line.Text) ?? Target(NativeName, line.Text) ?? "", line));
        }
        if (Enabled("anr"))
        {
            if (Target(AnrEvent, line.Text) is { } eventTarget) result.Add(RecordAnr(eventTarget, line, fromEvent: true));
            else if (Target(AnrSummary, line.Text) is { } summaryTarget) result.Add(RecordAnr(summaryTarget, line, fromEvent: false));
        }
        if (Enabled("start") && !IsEnabledWord(Retry, line.Text))
        {
            var target = Target(MountFailure, line.Text);
            var named = Target(StartFailure, line.Text);
            target ??= named is not null && critical.Contains(named) ? named : null;
            if (target is not null && pendingStarts.Count < 256) pendingStarts.TryAdd(target, line);
        }
        if (Enabled("watchdog") && Target(Watchdog, line.Text) is { } reason)
            result.Add(Record("watchdog", reason, line));
        if (Enabled("io") && (Target(Io, line.Text) ?? Target(FileSystem, line.Text)) is { } storage)
            result.Add(Record("io", storage, line));
        return result;
    }

    public IReadOnlyList<Finding> Tick(DateTimeOffset now, bool complete = false)
    {
        List<Finding> result = [];
        CollectExpired(result, now, 0, complete);
        return result;
    }

    private bool Enabled(string id) => options.Enabled(RuleCatalog.Get(id), scope);
    private static bool IsEnabledWord(Regex expression, string value) => expression.IsMatch(value);
    private static string? Target(Regex expression, string value) => expression.Match(value) is { Success: true } match
        ? match.Groups["target"].Value.TrimEnd('.', ':') : null;

    private Finding RecordAnr(string target, LogLine line, bool fromEvent)
    {
        var timestamp = ReadAndroidTime(line.Text);
        var paired = pendingAnrs.FindIndex(candidate => candidate.FromEvent != fromEvent &&
            string.Equals(candidate.Finding.Target, target, StringComparison.OrdinalIgnoreCase) && IsAnrPair(candidate, line, timestamp));
        if (paired >= 0)
        {
            var existing = pendingAnrs[paired].Finding;
            pendingAnrs.RemoveAt(paired);
            return existing with { Latest = line };
        }
        var rule = RuleCatalog.Get("anr");
        var finding = new Finding(Guid.NewGuid(), rule.Id, rule.Title, rule.Severity, target, line, line);
        if (pendingAnrs.Count >= 256) pendingAnrs.RemoveAt(0);
        pendingAnrs.Add(new(finding, fromEvent, timestamp));
        return finding;
    }

    private bool IsAnrPair(PendingAnr candidate, LogLine line, (decimal Seconds, bool Epoch)? timestamp)
    {
        if (candidate.Timestamp is { } previous && timestamp is { } current && previous.Epoch == current.Epoch)
            return Math.Abs(current.Seconds - previous.Seconds) <= AnrPairSeconds;
        var first = candidate.Finding.First;
        return first.Backfill == line.Backfill && (realtime
            ? Math.Abs((line.Time - first.Time).TotalSeconds) <= AnrPairSeconds
            : line.Number - first.Number <= 120);
    }

    private static (decimal Seconds, bool Epoch)? ReadAndroidTime(string text)
    {
        var match = AndroidTimestamp.Match(text);
        if (decimal.TryParse(match.Groups["epoch"].ValueSpan, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var epoch))
            return (epoch, true);
        if (DateTime.TryParseExact(match.Groups["threadtime"].ValueSpan, "MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture, DateTimeStyles.None, out var threadtime))
            return (threadtime.Ticks / (decimal)TimeSpan.TicksPerSecond, false);
        return null;
    }

    private sealed record PendingAnr(Finding Finding, bool FromEvent, (decimal Seconds, bool Epoch)? Timestamp);

    private void CollectExpired(List<Finding> result, DateTimeOffset now, long number, bool complete)
    {
        if (!Enabled("process")) pendingJava = null;
        if (pendingJava is { } java && (complete || number - java.Number > 8 || (realtime && now - java.Time >= TimeSpan.FromSeconds(1))))
        {
            result.Add(Record("process", "", java));
            pendingJava = null;
        }
        if (!Enabled("start")) pendingStarts.Clear();
        if (pendingStarts.Count == 0) return;
        foreach (var candidate in pendingStarts.ToArray())
        {
            if (!complete && (realtime ? now - candidate.Value.Time < TimeSpan.FromSeconds(5) : number - candidate.Value.Number <= 80)) continue;
            result.Add(Record("start", candidate.Key, candidate.Value));
            pendingStarts.Remove(candidate.Key);
        }
    }

    private Finding Record(string id, string target, LogLine first, LogLine? latest = null)
    {
        latest ??= first;
        var key = id + "\0" + target;
        if (target.Length > 0 && recent.TryGetValue(key, out var existing) && existing.Latest.Backfill == first.Backfill &&
            (realtime ? latest.Time - existing.Latest.Time <= TimeSpan.FromSeconds(Math.Clamp(options.RepeatSeconds, 1, 600)) : latest.Number - existing.Latest.Number <= 120))
        {
            var updated = existing with { Latest = latest, Count = existing.Count + 1 };
            recent[key] = updated;
            return updated;
        }
        var rule = RuleCatalog.Get(id);
        var finding = new Finding(Guid.NewGuid(), id, rule.Title, rule.Severity, target, first, latest);
        if (target.Length != 0)
        {
            if (recent.Count >= 1024) recent.Remove(recent.First().Key);
            recent[key] = finding;
        }
        return finding;
    }
}

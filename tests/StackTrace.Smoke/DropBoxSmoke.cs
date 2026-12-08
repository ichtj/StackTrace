using System.IO;
using System.IO.Compression;
using System.Text;
using StackTrace.Core;
using StackTrace.Desktop;

internal static class DropBoxSmoke
{
    private const string Anr = """
        Process: demo.app:worker
        PID: 521
        UID: 10123
        Package: demo.app v2 (1.1)
        Subject: executing service demo.app/.WorkerService
        Build: demo/vendor/device:14/ABC/123:user/release-keys

        CPU usage from 0ms to 4000ms later:
        ----- pid 521 at 2026-12-07 08:00:00 -----
        Cmd line: demo.app:worker
        "main" prio=5 tid=1 Native
        """;

    private const string Crash = """
        Process: demo.crash
        UID: 10124
        Package: demo.crash v3 (1.2)
        Build: demo/vendor/device:14/ABC/123:user/release-keys

        java.lang.IllegalStateException: activity is not attached
            at demo.crash.MainActivity.onStart(MainActivity.java:52)
        Caused by: java.lang.IllegalArgumentException: invalid state
            at demo.crash.Work.start(Work.java:32)
        """;

    public static async Task Run(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "dropbox")).FullName;
        var gzipPath = Path.Combine(folder, "android-report.gz");
        using (var file = File.Create(gzipPath))
        using (var gzip = new GZipStream(file, CompressionMode.Compress)) gzip.Write(Encoding.UTF8.GetBytes(Anr));
        var input = new InputPath(gzipPath, false);
        var archive = await DirectedWork.Scan(input, "", CancellationToken.None);
        var report = await Analyze(archive.Leaves().ToArray(), new());
        Assert(report.Files is [{ Lines: 11, Skipped: null, Findings: [{ RuleId: "anr", Count: 1, Target: "demo.app:worker", ProcessId: 521, First.Number: 1, Latest.Number: 5 }] }],
            "the renamed GZ DropBox ANR yields one finding with header and reason line numbers");
        var store = new LocalStore(root);
        store.SaveReport(report, new());
        var restored = store.LoadReport(report.Id);
        Assert(restored?.Files is [{ Findings: [{ ProcessId: 521, First.Number: 1, First.Text: "", Latest.Number: 5, Latest.Text: "" }] }],
            "history retains the PID and positions without saving raw DropBox evidence by default");
        store.DeleteReport(report.Id);

        var zipPath = Path.Combine(folder, "reports.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            WriteEntry(zip, "dropbox/data_app_anr@123.txt", Anr + "\nActivityManager: ANR in demo.app:worker\n");
            WriteEntry(zip, "dropbox/data_app_crash@456.txt", AddFatal(Crash));
            WriteEntry(zip, "dropbox/system_app_anr@789.txt", "Process: demo.system\nPID: 123\nSubject: Input dispatching timed out\n");
            WriteEntry(zip, "dropbox/system_app_crash@987.txt", "Process: demo.system\n\njava.lang.NullPointerException\n    at demo.system.Work.run(Work.java:5)\n");
        }

        var entries = (await DirectedWork.Scan(new(zipPath, false), "", CancellationToken.None)).Leaves().ToArray();
        var files = (await Analyze(entries, new())).Files;
        Assert(files.Length == 4 && files.All(file => file.Skipped is null && file.Findings is [{ Count: 1 }]) &&
            files.Count(file => file.Findings[0].RuleId == "anr") == 2 && files.Count(file => file.Findings[0].RuleId == "process") == 2 &&
            files.Single(file => file.Member?.Name.Contains("data_app_crash", StringComparison.Ordinal) == true).Findings[0].Target == "demo.crash",
            "all four DropBox tags use the member path and suppress duplicates from embedded Logcat signatures");

        var plain = Path.Combine(folder, "renamed-report.log");
        await File.WriteAllTextAsync(plain, Crash);
        var plainReport = await Analyze([new(plain, false)], new());
        Assert(plainReport.Files is [{ Findings: [{ RuleId: "process", Target: "demo.crash", ProcessId: null, First.Number: 1, Latest.Number: 6 }] }],
            "a renamed plain crash report identifies the Java exception without FATAL EXCEPTION or a PID");

        var options = new AppSettings();
        options.Rules.Directed["anr"] = false;
        var crashes = (await Analyze(entries, options)).Files.SelectMany(file => file.Findings).ToArray();
        Assert(crashes.Length == 2 && crashes.All(finding => finding.RuleId == "process"),
            "the directed ANR switch applies to DropBox reports and embedded duplicates");
        options.Rules.Directed["anr"] = true;
        options.Rules.Directed["process"] = false;
        var enabled = (await Analyze(entries, options)).Files.SelectMany(file => file.Findings).ToArray();
        Assert(enabled.Length == 2 && enabled.All(finding => finding.RuleId == "anr"), "the directed crash switch does not disable ANR reporting");

        var falseAnr = await ReadText("data_app_anr@5.txt", "Process: demo.app\nPID: 123\nSubject: network request timed out\n");
        var falseCrash = await ReadText("data_app_crash@7.txt", "Process: demo.app\nPID: 123\n\njava.lang.IllegalStateException: handled in tests\n");
        var falseRenamed = await ReadText("renamed.txt", "Process: demo.app\nPID: 123\nSubject: Input dispatching timed out\n");
        Assert(falseAnr.Findings.Length == 0 && falseCrash.Findings.Length == 0 && falseRenamed.Findings.Length == 0,
            "labels, generic timeouts, isolated exceptions and weak renamed candidates do not trigger DropBox rules");
    }

    public static async Task Device(AppSettings settings, string path)
    {
        var archive = await DirectedWork.Scan(new(path, false, settings.AdbSerial), settings.AdbPath, CancellationToken.None);
        var report = await Analyze(archive.Leaves().ToArray(), settings);
        var file = report.Files.Single();
        Assert(file is { Lines: > 0, Member: not null, Skipped: null, Findings: [{ RuleId: "anr", Count: 1, Target.Length: > 0, ProcessId: > 0 }] },
            $"real ADB DropBox ANR archive: read {file.Lines} lines and identified one ANR");
    }

    public static async Task DeviceCrashes(AppSettings settings)
    {
        var adb = new AdbClient(settings.AdbPath, settings.AdbSerial);
        var paths = await adb.Find("/data/system/dropbox", false, false, DirectedWork.EntryLimit, CancellationToken.None);
        var samples = paths.Where(path => Path.GetFileName(path) is { } name &&
            (name.StartsWith("data_app_crash@", StringComparison.Ordinal) || name.StartsWith("system_app_crash@", StringComparison.Ordinal))).Take(8).ToArray();
        Assert(samples.Length > 0, "connected device has a readable DropBox crash sample");
        var files = new List<InputPath>();
        foreach (var path in samples)
        {
            var tree = await DirectedWork.Scan(new(path, false, settings.AdbSerial), settings.AdbPath, CancellationToken.None);
            files.AddRange(tree.Leaves());
        }
        var report = await Analyze(files.ToArray(), settings);
        Assert(report.Files.Length == samples.Length && report.Files.All(file => file is
            { Lines: > 0, Skipped: null, Findings: [{ RuleId: "process", Count: 1, Target.Length: > 0 }] }),
            $"real ADB DropBox crash reports: {samples.Length} files each identified one process crash");
    }

    private static string AddFatal(string report) => report.Replace("\n\njava.lang.", "\n\nFATAL EXCEPTION: main\njava.lang.", StringComparison.Ordinal);

    private static async Task<FileAnalysis> ReadText(string name, string text)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(text));
        return await FileAnalyzer.AnalyzeAsync(stream, name, "本地", new(), CancellationToken.None);
    }

    private static void WriteEntry(ZipArchive zip, string name, string text)
    {
        using var stream = zip.CreateEntry(name).Open();
        stream.Write(Encoding.UTF8.GetBytes(text));
    }

    private static Task<AnalysisReport> Analyze(InputPath[] inputs, AppSettings options) =>
        DirectedWork.Analyze(inputs, options, new Progress<(int, int, string)>(), CancellationToken.None);

    private static void Assert(bool result, string text)
    {
        if (!result) throw new InvalidOperationException(text);
        Console.WriteLine("PASS: " + text);
    }
}

using System.IO;
using System.Text;
using StackTrace.Core;
using StackTrace.Desktop;

var root = Directory.CreateTempSubdirectory("stacktrace-smoke-").FullName;
try
{
    await Rules();
    await Files(root);
    await ArchiveSmoke.Run(root);
    await PreviewSmoke.Run(root);
    await DropBoxSmoke.Run(root);
    Storage(root);
    if (args.Contains("--bundled-adb")) await BundledAdbChecks(root);
    var device = args.Contains("--adb") ? await Device() : null;
    var dropBoxArg = Array.IndexOf(args, "--dropbox-anr");
    if (dropBoxArg >= 0)
    {
        if (device is null || args.Length <= dropBoxArg + 1) throw new ArgumentException("Pass --adb --dropbox-anr <device path>.");
        await DropBoxSmoke.Device(device, args[dropBoxArg + 1]);
    }
    if (args.Contains("--dropbox-crash")) await DropBoxSmoke.DeviceCrashes(device ?? throw new ArgumentException("Pass --adb with --dropbox-crash."));
    if (args.Contains("--serial")) await Serial(root);
    if (args.Contains("--ui")) await VisualSmoke.Run(root, args.Length > 1 && args[^2] == "--ui" ? args[^1] : null, device);
    Console.WriteLine("PASS: StackTrace smoke tests");
}
finally { Directory.Delete(root, recursive: true); }

static void Expect(bool success, string name)
{
    if (!success) throw new InvalidOperationException(name);
    Console.WriteLine("PASS: " + name);
}

static async Task Rules()
{
    var start = DateTimeOffset.Now;
    var options = new RuleOptions();
    Expect(CaptureSession.TryEpoch(" 1796377527.746000  245  281 E Test: example", out var seconds) && seconds == 1796377527.746000m &&
        !CaptureSession.TryEpoch("--------- beginning of main", out _), "logcat watermark recognizes a padded epoch and ignores dividers");
    var serial = new RuleEngine(options, LogScope.Serial, realtime: true);
    var logcat = new RuleEngine(options, LogScope.Logcat, realtime: true);
    Expect(serial.Push(new(1, start, "init: Failed to mount /data")).Count == 0 &&
        serial.Push(new(2, start.AddSeconds(1), "init: Mounted /data successfully")).Count == 0 &&
        serial.Tick(start.AddSeconds(8)).Count == 0, "recovered startup is not an error");
    serial.Push(new(3, start.AddSeconds(8), "init: Failed to mount /vendor"));
    Expect(serial.Tick(start.AddSeconds(14)).Single().RuleId == "start", "unrecovered startup is reported after observation");
    var disk = serial.Push(new(4, start.AddSeconds(15), "Buffer I/O error on dev mmcblk0, logical block 1")).Single();
    var repeated = serial.Push(new(5, start.AddSeconds(16), "Buffer I/O error on dev mmcblk0, logical block 2")).Single();
    Expect(disk.Id == repeated.Id && repeated.Count == 2 && repeated.First.Number == 4 && repeated.Latest.Number == 5, "repeat retains first and latest evidence");
    var other = logcat.Push(new(1, start.AddSeconds(16), "Buffer I/O error on dev mmcblk0, logical block 2", Backfill: true)).Single();
    Expect(other.Id != disk.Id && other.Count == 1 && other.First.Backfill, "sources stay independent and backfill is preserved");
    Expect(serial.Push(new(6, start.AddSeconds(17), "E AndroidRuntime: FATAL EXCEPTION: main")).Count == 0, "serial can have a different rule selection");
    logcat.Push(new(2, start.AddSeconds(17), "E AndroidRuntime: FATAL EXCEPTION: main"));
    var crash = logcat.Push(new(3, start.AddSeconds(17), "E AndroidRuntime: Process: one.app, PID: 900")).Single();
    Expect(crash.Target == "one.app" && crash.Id != other.Id, "different issues remain separate and Java process name is recovered");
    Expect(serial.Push(new(7, start.AddSeconds(18), "watchdog: initialized normally")).Count == 0 &&
        serial.Push(new(8, start.AddSeconds(18), "androidboot.bootreason=watchdog")).Single().RuleId == "watchdog", "requires an explicit watchdog reboot reason");
    await Anr(start, options);
    using var binary = new MemoryStream([0x7F, 0x45, 0x4C, 0x46, 0x02, 0x00, 0x00, 0x01]);
    var invalid = await FileAnalyzer.AnalyzeAsync(binary, "without-extension", "local", options, CancellationToken.None);
    Expect(invalid.Skipped is not null && invalid.Findings.Length == 0, "non-text has a skip reason");
    using var lateBinary = new MemoryStream(Encoding.UTF8.GetBytes(new string('a', 5000) + "\n\0\0"));
    Expect((await FileAnalyzer.AnalyzeAsync(lateBinary, "tail", "local", options, CancellationToken.None)).Skipped is not null, "rejects files that turn binary after the probe");
}

static async Task Anr(DateTimeOffset start, RuleOptions options)
{
    const string firstEvent = "12-04 18:10:18.855  410  523 I am_anr: [0,123,demo.app,550,Input dispatching timed out]";
    const string firstSummary = "12-04 18:10:22.185  410  523 E ActivityManager: ANR in demo.app (demo.app/.MainActivity)";
    const string secondEvent = "12-04 18:10:43.840  410  612 I am_anr: [0,456,demo.app,550,executing service demo.app/.Service]";
    const string secondSummary = "12-04 18:10:46.000  410  612 E ActivityManager: ANR in demo.app";
    var engine = new RuleEngine(options, LogScope.Logcat, realtime: true);
    var first = engine.Push(new(1, start, firstEvent)).SingleOrDefault();
    Expect(first is { RuleId: "anr", Target: "demo.app", Severity: Severity.High }, "logcat reports am_anr as a high-severity application not responding event");
    var paired = engine.Push(new(2, start.AddSeconds(3), firstSummary)).Single();
    Expect(paired.Id == first!.Id && paired.Count == 1 && paired.First.Text == firstEvent && paired.Latest.Text == firstSummary,
        "the am_anr and ActivityManager records keep both evidence lines but count as one occurrence");
    var second = engine.Push(new(3, start.AddSeconds(25), secondEvent)).Single();
    Expect(second.Id != first.Id && engine.Push(new(4, start.AddSeconds(28), secondSummary)).Single().Id == second.Id,
        "another ANR for the same package within the generic repeat window is separate");

    var serial = new RuleEngine(options, LogScope.Serial, realtime: true);
    Expect(serial.Push(new(1, start, firstSummary)).Count == 0, "ANR is not enabled on serial by default");
    options.Serial["anr"] = true;
    Expect(serial.Push(new(2, start, firstSummary)).Single().Target == "demo.app", "ANR can be enabled on serial independently");
    options.Serial.Remove("anr");
    Expect(engine.Push(new(5, start.AddSeconds(30), "12-04 18:10:48.000  700  702 W MyApp: Showing help: ANR in demo.app")).Count == 0 &&
        engine.Push(new(6, start.AddSeconds(30), "Input dispatching timed out")).Count == 0,
        "generic timeout and quoted ANR messages do not trigger the rule");

    using var text = new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\n', firstSummary, secondEvent, secondSummary)));
    var report = await FileAnalyzer.AnalyzeAsync(text, "anr-log", "本地", options, CancellationToken.None);
    Expect(report.Findings is
        [{ RuleId: "anr", Count: 1, First.Number: 1, Latest.Number: 1 }, { RuleId: "anr", Count: 1, First.Number: 2, Latest.Number: 3 }],
        "file analysis uses original Android timestamps to distinguish separate ANRs even when lines are adjacent");

    using var backfill = new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\n', secondSummary, secondEvent)));
    var reverse = await FileAnalyzer.AnalyzeAsync(backfill, "mixed-order", "本地", options, CancellationToken.None);
    Expect(reverse.Findings is [{ RuleId: "anr", Count: 1, First.Number: 1, Latest.Number: 2 }],
        "paired evidence is recognized in either delivery order");

    var epoch = new RuleEngine(options, LogScope.Logcat, realtime: true);
    var buffered = epoch.Push(new(1, start, " 1796377527.746000  410  523 I am_anr: [0,123,demo.app,550,reason]", Backfill: true)).Single();
    var liveSummary = epoch.Push(new(2, start.AddSeconds(1), " 1796377531.000000  410  523 E ActivityManager: ANR in demo.app")).Single();
    Expect(liveSummary.Id == buffered.Id && liveSummary.First.Backfill && liveSummary.Count == 1,
        "a live summary for the same timestamped backfilled ANR does not create a new alert");
}

static async Task Files(string root)
{
    var folder = Directory.CreateDirectory(Path.Combine(root, "tree", "first", "second"));
    var plaintext = Path.Combine(folder.FullName, "no-extension");
    await File.WriteAllTextAsync(plaintext, "Kernel panic - not syncing: test\nBuffer I/O error on dev mmcblk0, logical block 1\n");
    var utf16 = Path.Combine(folder.FullName, "utf16.data");
    await File.WriteAllTextAsync(utf16, "正常中文\n", Encoding.Unicode);
    var archive = Path.Combine(folder.FullName, "misleading.log");
    await File.WriteAllBytesAsync(archive, [0x50, 0x4B, 0x03, 0x04, 0x00, 0x00]);
    var tree = await DirectedWork.Scan(new(Path.Combine(root, "tree"), true), "", CancellationToken.None);
    Expect(tree.Children[0].Children[0].Children.Count == 3, "nested directory tree retains individual files");
    var leaves = tree.Leaves().ToArray();
    var outcome = await DirectedWork.Analyze(leaves, new(), new Progress<(int, int, string)>(), CancellationToken.None);
    Expect(outcome.Problems == 2 && outcome.Skipped == 1 && outcome.Files.Single(file => file.Path == plaintext).Findings.Length == 2, "extensionless text is analyzed and issues are listed independently");
    Expect(outcome.Files.Single(file => file.Path == utf16).Lines == 1 && outcome.Files.Single(file => file.Path == archive).Skipped!.Contains("压缩"), "UTF-16 text is read and misnamed archives are skipped explicitly");
    tree.Children[0].Selected = false;
    Expect(!tree.Leaves().Any(), "unchecking a folder excludes its descendants");
}

static void Storage(string root)
{
    var store = new LocalStore(root);
    var options = new AppSettings { RawMb = 8, SegmentMb = 1, RawDays = 2 };
    var now = DateTimeOffset.Now;
    var evidence = new LogLine(1, now, "Kernel panic - not syncing: evidence-private");
    var finding = new RuleEngine(options.Rules, LogScope.Serial, true).Push(evidence).Single();
    var report = new AnalysisReport(Guid.NewGuid(), now, "串口", "系统崩溃", [new("串口", "串口", 5, [finding])]);
    store.SaveReport(report, options);
    Expect(store.ListReports().Length == 1 && store.LoadReport(report.Id)!.Files[0].Findings[0].First.Text == "", "automatic reports retain no raw log text");
    store.SaveReport(report, options, includeEvidence: true);
    store.SaveReport(report, options);
    Expect(store.LoadReport(report.Id)!.Files[0].Findings[0].First.Text == evidence.Text, "explicit evidence survives an automatic update");
    var expired = Path.Combine(root, "reports", $"report-{report.Id:N}.data.json");
    File.SetLastWriteTimeUtc(expired, DateTime.UtcNow.AddDays(-60));
    store.CleanReports(options);
    Expect(store.ListReports().Length == 0 && store.LoadReport(report.Id) is null, "retention removes expired summaries and evidence together");

    var folder = Directory.CreateDirectory(store.RawDirectory(options)).FullName;
    var old = Path.Combine(folder, "capture-expired.log");
    File.WriteAllText(old, "past");
    File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-3));
    var unmanaged = Path.Combine(folder, "external.log");
    File.WriteAllText(unmanaged, "not managed");
    using (var raw = new RawArchive(folder, options))
    {
        var reference = raw.Append(LogScope.Serial, evidence);
        var longLine = evidence with { Text = new string('z', 15000) };
        for (var index = 0; index < 770; index++) raw.Append(index % 2 == 0 ? LogScope.Serial : LogScope.Logcat, longLine);
        var latest = raw.Append(LogScope.Serial, evidence);
        raw.Flush();
        Expect(!File.Exists(old) && File.Exists(unmanaged), "aged captures are cleaned without touching other files");
        Expect(RawArchive.ReadLine(latest)!.Contains(evidence.Text), "a stored line can be read by exact offset");
        Expect(!File.Exists(reference.Path) && Directory.GetFiles(folder, "capture-*.log").Sum(path => new FileInfo(path).Length) <= 8L * 1024 * 1024, "rollover and disk usage stay within the cap");
    }
    var buffer = new LiveBuffer(1, 1);
    buffer.Add(evidence with { Time = now.AddMinutes(-2) });
    buffer.Add(evidence with { Number = 2 });
    Expect(buffer.Snapshot().Select(line => line.Number).SequenceEqual([2L]), "in-memory retention evicts old entries");
}

static async Task BundledAdbChecks(string root)
{
    var builtIn = BundledAdb.GetExecutable() ?? throw new InvalidOperationException("Build with AdbToolsDirectory to run the bundled ADB smoke test.");
    var folder = Path.GetDirectoryName(builtIn)!;
    Expect(AdbClient.ResolveExecutable("") == builtIn && AdbClient.ResolveExecutable(" ") == builtIn &&
        new[] { "adb.exe", "AdbWinApi.dll", "AdbWinUsbApi.dll", "NOTICE.txt" }.All(name => File.Exists(Path.Combine(folder, name))),
        "default ADB resolves to the embedded payload and required files are extracted");
    var custom = Path.Combine(root, "custom-adb.exe");
    File.Copy(builtIn, custom);
    Expect(AdbClient.ResolveExecutable(custom) == custom, "a custom executable overrides bundled ADB");
    var missingReported = false;
    try { AdbClient.ResolveExecutable(Path.Combine(root, "missing-adb.exe")); }
    catch (IOException) { missingReported = true; }
    Expect(missingReported, "a missing custom ADB path reports an error instead of falling back");
    await new AdbClient("").Devices(CancellationToken.None);
    Console.WriteLine("PASS: the bundled ADB executable completes device enumeration");
}

static async Task<AppSettings> Device()
{
    var path = AdbClient.ResolveExecutable("");
    var connected = (await new AdbClient(path).Devices(CancellationToken.None)).Single(device => device.State == "device");
    var adb = new AdbClient(path, connected.Serial);
    var now = await adb.DeviceTime(CancellationToken.None);
    Expect(now > 0, "reads the actual device clock for the logcat watermark");
    var directories = await adb.Find("/sdcard", true, false, DirectedWork.EntryLimit, CancellationToken.None);
    var files = await adb.Find("/sdcard", false, false, DirectedWork.EntryLimit, CancellationToken.None);
    var entries = directories.Concat(files).ToArray();
    Expect(entries.Length > 0 && entries.All(entry => entry.StartsWith("/sdcard/", StringComparison.Ordinal)), "lists actual /sdcard entries without reading their contents");
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var hasLine = false;
    try
    {
        await adb.Logcat(1.000001m, async (stream, token) =>
        {
            using var reader = new StreamReader(stream, leaveOpen: true);
            var lines = new BoundedLines(reader);
            while (await lines.ReadAsync(token) is { } line)
            {
                if (!CaptureSession.TryEpoch(line, out var timestamp) || timestamp > now + 60) continue;
                hasLine = true;
                timeout.Cancel();
            }
            return true;
        }, timeout.Token);
    }
    catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
    Expect(hasLine, "receives actual timestamped logcat output without saving it");
    await ArchiveSmoke.Device(path, connected.Serial);
    return new() { AdbPath = path, AdbSerial = connected.Serial, DeviceRoot = "/sdcard", DirectoryKeyword = Guid.NewGuid().ToString("N") };
}

static async Task Serial(string root)
{
    var available = WindowsPorts.List();
    var port = available.Single(item => item.Name == "COM3");
    Expect(port.Key.StartsWith("USB|", StringComparison.Ordinal), "COM3 has a USB topology binding");
    var session = new CaptureSession(new() { PortKey = port.Key, PortName = port.Name, RawEnabled = false }, new LocalStore(root));
    session.Start();
    try
    {
        var until = DateTimeOffset.Now.AddSeconds(5);
        while (DateTimeOffset.Now < until && !session.State(LogScope.Serial).Active) await Task.Delay(50);
        Expect(session.State(LogScope.Serial).Active, "opens COM3 read-only without an ADB binding");
    }
    finally { await session.StopAsync(); }
}

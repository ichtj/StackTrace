using System.Text;
using System.Text.Json;

namespace StackTrace.Core;

public sealed class AppSettings
{
    public string PortKey { get; set; } = "";
    public string PortName { get; set; } = "";
    public int BaudRate { get; set; } = 1500000;
    public int DataBits { get; set; } = 8;
    public string Parity { get; set; } = "None";
    public string StopBits { get; set; } = "One";
    public string FlowControl { get; set; } = "None";
    public string AdbPath { get; set; } = "";
    public string AdbSerial { get; set; } = "";
    public string DeviceRoot { get; set; } = "/sdcard";
    public string DirectoryKeyword { get; set; } = "log";
    public int BufferMinutes { get; set; } = 30;
    public int BufferMb { get; set; } = 64;
    public bool RawEnabled { get; set; } = true;
    public string RawDirectory { get; set; } = "";
    public int RawDays { get; set; } = 7;
    public int RawMb { get; set; } = 1024;
    public int SegmentMb { get; set; } = 16;
    public bool HistoryEnabled { get; set; } = true;
    public int HistoryDays { get; set; } = 30;
    public int HistoryMb { get; set; } = 128;
    public bool Notifications { get; set; } = true;
    public RuleOptions Rules { get; set; } = new();
}

public sealed class LiveBuffer(int minutes, int megabytes)
{
    private readonly Queue<LogLine> entries = new();
    private readonly object gate = new();
    private readonly long maximum = Math.Clamp(megabytes, 1, 256) * 1024L * 1024;
    private readonly TimeSpan age = TimeSpan.FromMinutes(Math.Clamp(minutes, 1, 1440));
    private long bytes;

    public void Add(LogLine line)
    {
        lock (gate)
        {
            entries.Enqueue(line);
            bytes += Footprint(line);
            Trim(line.Time);
        }
    }

    public LogLine[] Snapshot(int last = int.MaxValue, long? around = null)
    {
        lock (gate)
        {
            Trim(DateTimeOffset.Now);
            if (around is not { } position) return entries.Skip(Math.Max(0, entries.Count - last)).ToArray();
            return entries.Where(line => line.Number >= position - last / 2 && line.Number <= position + last / 2).ToArray();
        }
    }

    private void Trim(DateTimeOffset now)
    {
        while (entries.TryPeek(out var first) && (bytes > maximum || first.Time < now - age)) bytes -= Footprint(entries.Dequeue());
    }

    private static long Footprint(LogLine line) => 144L + 2L * (line.Text.Length + (line.Raw?.Path.Length ?? 0));
}

public sealed record AnalysisReport(Guid Id, DateTimeOffset Created, string Source, string Title, FileAnalysis[] Files)
{
    public int Problems => Files.Sum(file => file.Findings.Length);
    public int Skipped => Files.Count(file => file.Skipped is not null);
    public AnalysisReport WithoutEvidence() => this with
    {
        Files = Files.Select(file => file with
        {
            Findings = file.Findings.Select(finding => finding with
            {
                First = finding.First with { Text = "" }, Latest = finding.Latest with { Text = "" }
            }).ToArray()
        }).ToArray()
    };
}

public sealed record ReportSummary(Guid Id, DateTimeOffset Time, string Source, string Title, int Problems, int Skipped);
public sealed record ReviewCase(Guid FindingId, string RuleId, string Target, Verdict Verdict, string Notes, string? Evidence, DateTimeOffset Time);

public sealed class LocalStore
{
    private readonly JsonSerializerOptions json = new() { WriteIndented = false, MaxDepth = 32 };
    private readonly object gate = new();
    private readonly string reports;
    private readonly string settings;
    private readonly string cases;
    private DateTimeOffset nextCleanup;

    public LocalStore(string root)
    {
        Root = root;
        reports = Path.Combine(root, "reports");
        settings = Path.Combine(root, "settings.json");
        cases = Path.Combine(root, "cases.json");
    }

    public string Root { get; }
    public string RawDirectory(AppSettings options) => string.IsNullOrWhiteSpace(options.RawDirectory)
        ? Path.Combine(Root, "captures") : Path.Combine(Path.GetFullPath(options.RawDirectory), "StackTrace Captures");

    public AppSettings LoadSettings() => Read<AppSettings>(settings) ?? new();
    public void SaveSettings(AppSettings value) => Write(settings, value);

    public void SaveReport(AnalysisReport report, AppSettings options, bool includeEvidence = false)
    {
        lock (gate)
        {
            if (includeEvidence) Write(EvidencePath(report.Id), Evidence(report));
            var safe = report.WithoutEvidence();
            Write(ReportPath(safe.Id), safe);
            Write(SummaryPath(safe.Id), new ReportSummary(safe.Id, safe.Created, safe.Source, safe.Title, safe.Problems, safe.Skipped));
            if (DateTimeOffset.Now >= nextCleanup) CleanReports(options);
        }
    }

    public ReportSummary[] ListReports()
    {
        lock (gate)
            return Directory.Exists(reports) ? Directory.EnumerateFiles(reports, "report-*.index.json")
                .Select(Read<ReportSummary>).OfType<ReportSummary>().OrderByDescending(item => item.Time).ToArray() : [];
    }

    public AnalysisReport? LoadReport(Guid id)
    {
        lock (gate)
        {
            var report = Read<AnalysisReport>(ReportPath(id));
            var evidence = Read<Dictionary<Guid, string[]>>(EvidencePath(id));
            if (report is null || evidence is null) return report;
            return report with
            {
                Files = report.Files.Select(file => file with
                {
                    Findings = file.Findings.Select(finding => evidence.TryGetValue(finding.Id, out var lines) && lines.Length == 2
                        ? finding with { First = finding.First with { Text = lines[0] }, Latest = finding.Latest with { Text = lines[1] } }
                        : finding).ToArray()
                }).ToArray()
            };
        }
    }

    public void DeleteReport(Guid id)
    {
        lock (gate)
        {
            File.Delete(SummaryPath(id));
            File.Delete(ReportPath(id));
            File.Delete(EvidencePath(id));
        }
    }

    public void CleanReports(AppSettings options)
    {
        lock (gate)
        {
            nextCleanup = DateTimeOffset.Now.AddSeconds(20);
            if (!Directory.Exists(reports)) return;
            var entries = Directory.EnumerateFiles(reports, "report-*.data.json").Select(path => new FileInfo(path))
                .OrderByDescending(item => item.LastWriteTimeUtc).ToArray();
            var cutoff = DateTime.UtcNow.AddDays(-Math.Clamp(options.HistoryDays, 1, 730));
            long total = 0;
            var maximum = Math.Clamp(options.HistoryMb, 1, 4096) * 1024L * 1024;
            var accepted = 0;
            foreach (var entry in entries)
            {
                if (!Guid.TryParseExact(entry.Name[7..^10], "N", out var id)) continue;
                var bytes = entry.Length + Length(SummaryPath(id)) + Length(EvidencePath(id));
                if (entry.LastWriteTimeUtc < cutoff || total + bytes > maximum || accepted >= 2500) DeleteReport(id);
                else { total += bytes; accepted++; }
            }
        }
    }

    public ReviewCase[] Cases() { lock (gate) return Read<ReviewCase[]>(cases) ?? []; }
    public void SaveCase(ReviewCase item)
    {
        lock (gate)
        {
            var existing = Cases();
            var bounded = item with { Notes = Bound(item.Notes, 2000), Evidence = item.Evidence is null ? null : Bound(item.Evidence, 4096) };
            Write(cases, new[] { bounded }.Concat(existing.Where(old => old.FindingId != item.FindingId)).Take(500).ToArray());
        }
    }
    public void DeleteCase(Guid id) { lock (gate) Write(cases, Cases().Where(item => item.FindingId != id).ToArray()); }

    private string ReportPath(Guid id) => Path.Combine(reports, $"report-{id:N}.data.json");
    private string EvidencePath(Guid id) => Path.Combine(reports, $"report-{id:N}.evidence.json");
    private string SummaryPath(Guid id) => Path.Combine(reports, $"report-{id:N}.index.json");
    private static long Length(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;
    private static string Bound(string text, int length) => text.Length > length ? text[..length] : text;
    private static Dictionary<Guid, string[]> Evidence(AnalysisReport report) => report.Files.SelectMany(file => file.Findings)
        .Where(finding => finding.First.Text.Length != 0 || finding.Latest.Text.Length != 0)
        .Take(2000).ToDictionary(finding => finding.Id, finding => new[] { Bound(finding.First.Text, 4096), Bound(finding.Latest.Text, 4096) });

    private T? Read<T>(string path)
    {
        try { using var input = File.OpenRead(path); return JsonSerializer.Deserialize<T>(input, json); }
        catch (FileNotFoundException) { return default; }
        catch (DirectoryNotFoundException) { return default; }
        catch (JsonException) { return default; }
    }

    private void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var output = File.Create(temporary)) JsonSerializer.Serialize(output, value, json);
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}

public sealed class RawArchive(string folder, AppSettings options) : IDisposable
{
    private readonly object gate = new();
    private readonly Dictionary<LogScope, FileStream> current = [];
    private DateTimeOffset nextCleanup;

    public RawLocation Append(LogScope source, LogLine line)
    {
        var bytes = Encoding.UTF8.GetBytes($"{line.Time:O}\t{line.Number}\t{(line.Backfill ? "补读\t" : "")} {line.Text}\n");
        lock (gate)
        {
            var cap = Math.Clamp(options.SegmentMb, 1, Math.Max(1, options.RawMb / 4)) * 1024L * 1024;
            if (!current.TryGetValue(source, out var stream) || stream.Position + bytes.Length > cap)
            {
                stream?.Dispose();
                current.Remove(source);
                Directory.CreateDirectory(folder);
                var path = Path.Combine(folder, $"capture-{line.Time:yyyyMMdd-HHmmss}-{source}-{Guid.NewGuid():N}.log");
                current[source] = stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 32 * 1024);
                Clean(true);
            }
            var location = new RawLocation(stream.Name, stream.Position);
            stream.Write(bytes);
            return location;
        }
    }

    public void Flush()
    {
        lock (gate)
        {
            foreach (var stream in current.Values) stream.Flush();
            Clean(false);
        }
    }

    private void Clean(bool force)
    {
        if (!force && DateTimeOffset.Now < nextCleanup) return;
        nextCleanup = DateTimeOffset.Now.AddSeconds(30);
        if (!Directory.Exists(folder)) return;
        var cutoff = DateTime.UtcNow.AddDays(-Math.Clamp(options.RawDays, 1, 730));
        var maximum = Math.Clamp(options.RawMb, 8, 65536) * 1024L * 1024;
        var open = current.Values.ToDictionary(stream => stream.Name, stream => stream.Position, StringComparer.OrdinalIgnoreCase);
        var nextSegmentCapacity = Math.Clamp(options.SegmentMb, 1, Math.Max(1, options.RawMb / 4)) * 1024L * 1024;
        var total = Math.Max(open.Values.Sum(), open.Count * nextSegmentCapacity);
        var kept = open.Count;
        foreach (var entry in Directory.EnumerateFiles(folder, "capture-*.log").Select(path => new FileInfo(path)).OrderByDescending(file => file.LastWriteTimeUtc))
        {
            if (open.ContainsKey(entry.FullName)) continue;
            if (entry.LastWriteTimeUtc < cutoff || total + entry.Length > maximum || kept >= 4000) entry.Delete();
            else { total += entry.Length; kept++; }
        }
    }

    public static string? ReadLine(RawLocation? location)
    {
        if (location is null) return null;
        try
        {
            using var stream = new FileStream(location.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (location.Offset < 0 || location.Offset >= stream.Length) return null;
            stream.Position = location.Offset;
            using var reader = new StreamReader(stream);
            return reader.ReadLine();
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public void Dispose()
    {
        lock (gate)
        {
            foreach (var stream in current.Values) stream.Dispose();
            current.Clear();
            Clean(true);
        }
    }
}

using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Text;
using StackTrace.Core;
using StackTrace.Desktop;

internal static class ArchiveSmoke
{
    private const string Startup = "Kernel panic - not syncing: archive sample\n";
    private const string Disk = "Buffer I/O error on dev mmcblk0, logical block 1\n";

    public static async Task Run(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "archives")).FullName;
        var zipPath = CreateZip(Path.Combine(folder, "device-export"));
        var tarPath = Path.Combine(folder, "roll.tar");
        using (var stream = File.Create(tarPath)) WriteTar(stream);
        foreach (var name in new[] { "roll.tar.gz", "roll.tgz" })
        {
            using var file = File.Create(Path.Combine(folder, name));
            using var gzip = new GZipStream(file, CompressionMode.Compress);
            WriteTar(gzip);
        }
        var gzipPath = Path.Combine(folder, "boot.log.gz");
        using (var file = File.Create(gzipPath))
        using (var gzip = new GZipStream(file, CompressionMode.Compress)) gzip.Write(Encoding.UTF8.GetBytes(Startup));

        var folderTree = await DirectedWork.Scan(new(folder, true), "", CancellationToken.None);
        Assert(folderTree.Children.Count == 5 && folderTree.Children.All(node => node.Input.Archive), "folder scan expands local ZIP, TAR, TAR.GZ, TGZ and GZ");
        var zip = folderTree.Children.Single(node => node.Input.Path == zipPath);
        Assert(zip.Children.Single(node => node.Input.Directory).Children.Count == 2, "archive hierarchy groups duplicate filenames without merging them");
        var members = zip.Leaves().ToArray();
        Assert(members.Count(item => item.Problem is null) == 2 && members.Count(item => item.Problem?.Contains("嵌套") == true) == 1 &&
            members.Count(item => item.Problem?.Contains("不安全") == true) == 1, "nested archives and unsafe member paths are listed with skip reasons");

        var analysis = await Analyze(folderTree.Leaves().ToArray());
        var twice = analysis.Files.Where(file => file.Path == zipPath && file.Skipped is null).ToArray();
        Assert(analysis.Problems == 9 && analysis.Skipped == 5 && twice.Length == 2 && twice[0].Member != twice[1].Member &&
            twice[0].DisplayPath.Contains("level/repeat.log") && twice[0].Findings.Single().RuleId != twice[1].Findings.Single().RuleId,
            "archives report each selected log separately; other entries continue after skips");

        var store = new LocalStore(root);
        store.SaveReport(analysis, new());
        var saved = store.LoadReport(analysis.Id)!.Files.Single(file => file.Path == zipPath && file.Member?.Index == 1);
        var source = MainWindow.ReportPath(saved)!;
        Assert((await DirectedWork.Preview(source, "", 1, 10, CancellationToken.None)).Contains("Buffer I/O") &&
            (await Analyze([source])).Problems == 1, "history round trips the archive path and entry ordinal for preview and rerun");
        store.DeleteReport(analysis.Id);

        var only = zip.Children.Single(node => node.Input.Directory).Children[0];
        only.Selected = false;
        Assert(!zip.Leaves().Contains(only.Input), "individual archive files can be excluded");

        var corruptPath = Path.Combine(folder, "broken.zip");
        var bytes = File.ReadAllBytes(zipPath);
        var central = bytes.AsSpan().IndexOf("PK\x01\x02"u8);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(central + 16), 0);
        var nextCentral = central + 4 + bytes.AsSpan(central + 4).IndexOf("PK\x01\x02"u8);
        bytes[nextCentral + 8] |= 1;
        File.WriteAllBytes(corruptPath, bytes);
        var damaged = await Analyze((await DirectedWork.Scan(new(corruptPath, false), "", CancellationToken.None)).Leaves().ToArray());
        Assert(damaged.Files.Any(item => item.Skipped?.Contains("损坏") == true) && damaged.Files.Any(item => item.Skipped?.Contains("加密") == true),
            "CRC failures and encrypted ZIP entries are reported without treating them as logs");

        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(central + 24), (uint)Archives.OutputLimit + 1);
        File.WriteAllBytes(corruptPath, bytes);
        Assert((await DirectedWork.Scan(new(corruptPath, false), "", CancellationToken.None)).Input.Problem == Archives.OutputLimitMessage,
            "oversized ZIP entries are rejected before inflation");

        var footer = bytes.AsSpan().LastIndexOf("PK\x05\x06"u8);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(footer + 10), DirectedWork.EntryLimit + 1);
        File.WriteAllBytes(corruptPath, bytes);
        Assert((await DirectedWork.Scan(new(corruptPath, false), "", CancellationToken.None)).Input.Problem == Archives.EntryLimitMessage,
            "oversized ZIP directories are rejected before loading entries");
        var limited = await DirectedWork.Scan(new(zipPath, false), "", CancellationToken.None, limit: 2);
        Assert(limited.CountNodes() <= 2 && limited.Input.Problem?.Contains("上限") == true, "archive expansion honors the remaining batch tree budget");

        var invalidTar = Path.Combine(folder, "broken.tar");
        var headers = File.ReadAllBytes(tarPath);
        headers[0] ^= 1;
        File.WriteAllBytes(invalidTar, headers);
        Assert((await DirectedWork.Scan(new(invalidTar, false), "", CancellationToken.None)).Input.Problem?.Contains("损坏") == true,
            "TAR headers with invalid checksums are rejected");

        var truncatedGzip = Path.Combine(folder, "truncated.gz");
        File.WriteAllBytes(truncatedGzip, File.ReadAllBytes(gzipPath)[..^6]);
        Assert((await DirectedWork.Scan(new(truncatedGzip, false), "", CancellationToken.None)).Input.Problem?.Contains("损坏") == true,
            "truncated GZ streams are not silently treated as complete logs");

        File.Delete(zipPath);
        Assert((await Analyze([source])).Files.Single().Skipped is not null, "history marks the original archive unavailable without a retained copy");
    }

    public static async Task Device(string adb, string serial)
    {
        var before = Directory.GetFiles(Path.GetTempPath(), "stacktrace-archive-*.tmp").ToHashSet(StringComparer.OrdinalIgnoreCase);
        await CheckSample("/proc/config.gz", ArchiveFormat.Gzip, "Linux");
        await CheckSample("/system/etc/security/otacerts.zip", ArchiveFormat.Zip, "BEGIN CERTIFICATE");
        Assert(Directory.GetFiles(Path.GetTempPath(), "stacktrace-archive-*.tmp").All(before.Contains), "ADB archive temporary copies are deleted after use");

        async Task CheckSample(string remotePath, ArchiveFormat expectedFormat, string sampleText)
        {
            var device = new AdbClient(adb, serial);
            ArchiveFormat format;
            try
            {
                format = await device.ReadRawFile(remotePath, async (stream, token) =>
                {
                    var header = new byte[4];
                    await stream.ReadExactlyAsync(header, token);
                    return Archives.Detect(header);
                }, CancellationToken.None);
            }
            catch (IOException) { format = ArchiveFormat.None; }
            if (format != expectedFormat)
            {
                Console.WriteLine($"SKIP: connected device does not expose a readable {expectedFormat} fixture");
                return;
            }
            var archive = await DirectedWork.Scan(new(remotePath, false, serial), adb, CancellationToken.None);
            if (!archive.Input.Archive || archive.Input.Problem is not null) throw new InvalidOperationException("ADB archive did not expand: " + archive.Input.Problem);
            var child = archive.Leaves().First();
            Assert(child.Remote && child.Member is not null &&
                (await DirectedWork.Preview(child, adb, 1, 8, CancellationToken.None)).Contains(sampleText), $"real ADB {expectedFormat} expands and previews without changing device files");
            await using var view = new LogPreviewDocument(child, adb);
            await view.Loaded.WaitAsync(TimeSpan.FromSeconds(15));
            Assert(view.State is (> 0, true, null) && await view.Find(sampleText, null, backwards: false, CancellationToken.None) is not null,
                $"real ADB {expectedFormat} supports full-file search inside an archive member");
        }
    }

    public static string CreateZip(string path)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        Entry("level/repeat.log", Encoding.UTF8.GetBytes(Startup));
        Entry("level/repeat.log", Encoding.UTF8.GetBytes(Disk));
        Entry("nested.zip", "PK\x03\x04"u8.ToArray());
        Entry("../escape.log", Encoding.UTF8.GetBytes(Startup));
        return path;

        void Entry(string name, byte[] content)
        {
            using var member = zip.CreateEntry(name).Open();
            member.Write(content);
        }
    }

    private static Task<AnalysisReport> Analyze(InputPath[] inputs) =>
        DirectedWork.Analyze(inputs, new(), new Progress<(int, int, string)>(), CancellationToken.None);

    private static void WriteTar(Stream stream)
    {
        using var tar = new TarWriter(stream, TarEntryFormat.Pax, leaveOpen: true);
        using var startup = new MemoryStream(Encoding.UTF8.GetBytes(Startup));
        using var disk = new MemoryStream(Encoding.UTF8.GetBytes(Disk));
        tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "./vendor/boot") { DataStream = startup });
        tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, "./vendor/storage") { DataStream = disk });
        tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "link") { LinkName = "../../external" });
    }

    private static void Assert(bool result, string text)
    {
        if (!result) throw new InvalidOperationException(text);
        Console.WriteLine("PASS: " + text);
    }
}

using System.Buffers.Binary;
using System.Formats.Tar;
using System.IO.Compression;
using StackTrace.Core;

namespace StackTrace.Desktop;

internal enum ArchiveFormat { None, Zip, Tar, Gzip, Unsupported }

internal sealed record ArchiveItem(ArchiveMember Member, bool Directory, string? Problem = null);

internal static class Archives
{
    internal const int HeaderSize = 512;
    internal const long InputLimit = 512L * 1024 * 1024;
    internal const long OutputLimit = 2L * 1024 * 1024 * 1024;
    internal const string InputLimitMessage = "压缩包超过 512 MB 读取上限。";
    internal const string OutputLimitMessage = "压缩包超过 2 GB 解压上限。";
    internal const string EntryLimitMessage = "压缩包超过 3,000 项上限。";
    internal const string NestedMessage = "跳过嵌套压缩包。";
    private const string UnsupportedMessage = "不支持此压缩格式；目前支持 ZIP、TAR、TAR.GZ / TGZ 和 GZ。";
    private const string DamagedMessage = "压缩包或包内文件已损坏，或使用了不支持的压缩方式。";
    private const string LinkMessage = "跳过压缩包内的链接或特殊文件。";
    private const string MetadataLimitMessage = "压缩包目录或扩展元数据超过安全上限。";
    private static readonly string[] Suffixes = [".zip", ".tar", ".gz", ".tgz", ".7z", ".rar", ".bz2", ".xz", ".zst"];

    static Archives() => AppContext.SetSwitch("System.IO.Compression.UseStrictValidation", true);

    public static bool HasArchiveSuffix(string name) => Suffixes.Any(suffix => name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));

    public static ArchiveFormat Detect(ReadOnlySpan<byte> prefix)
    {
        if (prefix.StartsWith("PK\x03\x04"u8) || prefix.StartsWith("PK\x05\x06"u8)) return ArchiveFormat.Zip;
        if (prefix.Length >= 2 && prefix[0] == 0x1F && prefix[1] == 0x8B) return ArchiveFormat.Gzip;
        if (prefix.StartsWith(new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C }) || prefix.StartsWith("Rar!"u8) ||
            prefix.StartsWith("BZh"u8) || prefix.StartsWith(new byte[] { 0xFD, 0x37, 0x7A, 0x58, 0x5A, 0x00 }) ||
            prefix.StartsWith(new byte[] { 0x28, 0xB5, 0x2F, 0xFD })) return ArchiveFormat.Unsupported;
        return IsTar(prefix) ? ArchiveFormat.Tar : ArchiveFormat.None;
    }

    public static async Task Walk(Stream source, ArchiveFormat format, string name, Func<ArchiveMember, bool> wantsContent,
        Func<ArchiveItem, Stream?, Task> visit, bool verify, CancellationToken token)
    {
        if (source.Length > InputLimit) throw new IOException(InputLimitMessage);
        try
        {
            switch (format)
            {
                case ArchiveFormat.Zip:
                    await WalkZip(source, wantsContent, visit, verify, token).ConfigureAwait(false);
                    break;
                case ArchiveFormat.Tar:
                    await WalkTar(source, wantsContent, visit, token).ConfigureAwait(false);
                    break;
                case ArchiveFormat.Gzip:
                    using (var inflate = new GZipStream(source, CompressionMode.Decompress, leaveOpen: true))
                    using (var gzip = new ReadGuard(inflate, OutputLimit, OutputLimitMessage))
                    {
                        var inner = await gzip.Probe(token).ConfigureAwait(false);
                        if (inner == ArchiveFormat.Tar || name.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase) ||
                            name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
                        {
                            if (inner != ArchiveFormat.Tar && !gzip.HasZeroTarHeader) throw new InvalidDataException();
                            await WalkTar(gzip, wantsContent, visit, token).ConfigureAwait(false);
                        }
                        else
                        {
                            var member = new ArchiveMember(name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) && name.Length > 3 ? name[..^3] : name + ".out", 0);
                            var problem = inner != ArchiveFormat.None ? NestedMessage : null;
                            await visit(new(member, false, problem), problem is null && wantsContent(member) ? gzip : null).ConfigureAwait(false);
                        }
                        await Drain(gzip, token).ConfigureAwait(false);
                    }
                    break;
                case ArchiveFormat.Unsupported:
                    throw new IOException(UnsupportedMessage);
                default:
                    throw new IOException("原文件已不是支持的压缩包。");
            }
        }
        catch (Exception error) when (error is InvalidDataException or EndOfStreamException or FormatException or OverflowException or ArgumentException)
        { throw new IOException(DamagedMessage, error); }
    }

    private static async Task WalkZip(Stream source, Func<ArchiveMember, bool> wantsContent, Func<ArchiveItem, Stream?, Task> visit,
        bool verify, CancellationToken token)
    {
        CheckZipCount(source);
        using var zip = new ZipArchive(source, ZipArchiveMode.Read, leaveOpen: true);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            if (entry.Length < 0 || entry.Length > OutputLimit - total) throw new IOException(OutputLimitMessage);
            total += entry.Length;
        }
        for (var index = 0; index < zip.Entries.Count; index++)
        {
            token.ThrowIfCancellationRequested();
            var entry = zip.Entries[index];
            if (entry.FullName is "./" or ".") continue;
            var member = new ArchiveMember(entry.FullName, index);
            var fileType = (entry.ExternalAttributes >> 16) & 0xF000;
            var directory = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\') || fileType == 0x4000 || (entry.ExternalAttributes & 0x10) != 0;
            var item = new ArchiveItem(member, directory, PathProblem(member.Name) ??
                (fileType is not (0 or 0x4000 or 0x8000) ? LinkMessage : entry.IsEncrypted ? "跳过加密的压缩包条目。" : null));
            if (item.Problem is not null || directory || !wantsContent(member))
            {
                await visit(item, null).ConfigureAwait(false);
                continue;
            }
            try
            {
                using var data = entry.Open();
                using var checkedData = new ReadGuard(data, entry.Length, DamagedMessage, verify ? entry.Crc32 : null);
                var nested = await checkedData.Probe(token).ConfigureAwait(false) != ArchiveFormat.None;
                await visit(nested ? item with { Problem = NestedMessage } : item, nested ? null : checkedData).ConfigureAwait(false);
                if (verify && !nested) await Drain(checkedData, token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is InvalidDataException or EndOfStreamException or NotSupportedException)
            { await visit(item with { Problem = DamagedMessage }, null).ConfigureAwait(false); }
        }
    }

    private static async Task WalkTar(Stream source, Func<ArchiveMember, bool> wantsContent, Func<ArchiveItem, Stream?, Task> visit, CancellationToken token)
    {
        using var guarded = new ReadGuard(source, OutputLimit, OutputLimitMessage, guardTarHeaders: true);
        using var tar = new TarReader(guarded, leaveOpen: true);
        var index = 0;
        while (await tar.GetNextEntryAsync(copyData: false, token).ConfigureAwait(false) is { } entry)
        {
            guarded.SetTarPayloadLength(entry);
            if (index >= DirectedWork.EntryLimit) throw new IOException(EntryLimitMessage);
            var member = new ArchiveMember(entry.Name, index++);
            if (entry.EntryType == TarEntryType.GlobalExtendedAttributes || (entry.EntryType == TarEntryType.Directory && entry.Name is "." or "./")) continue;
            if (entry.Length > OutputLimit) throw new IOException(OutputLimitMessage);
            var directory = entry.EntryType == TarEntryType.Directory;
            var problem = PathProblem(entry.Name) ?? (directory || entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile ? null : LinkMessage);
            using var content = !directory && problem is null && wantsContent(member)
                ? new ReadGuard(entry.DataStream ?? Stream.Null, entry.Length, DamagedMessage) : null;
            if (content is not null && await content.Probe(token).ConfigureAwait(false) != ArchiveFormat.None) problem = NestedMessage;
            await visit(new(member, directory, problem), problem is null ? content : null).ConfigureAwait(false);
        }
    }

    private static async Task Drain(Stream stream, CancellationToken token) => await stream.CopyToAsync(Stream.Null, token).ConfigureAwait(false);

    private static string? PathProblem(string name)
    {
        if (name.Length is 0 or > 4096 || name[0] is '/' or '\\' || name.Contains(':') || name.Any(char.IsControl))
            return "跳过不安全的包内路径。";
        var segments = Segments(name);
        return segments.Length is 0 or > 64 || segments.Contains("..", StringComparer.Ordinal) ? "跳过不安全的包内路径。" : null;
    }

    internal static string[] Segments(string name) => name.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).Where(part => part != ".").ToArray();

    private static bool IsTar(ReadOnlySpan<byte> prefix)
    {
        if (prefix.Length < HeaderSize) return false;
        return prefix[257..].StartsWith("ustar"u8) || (prefix[0] != 0 && HasTarChecksum(prefix));
    }

    private static bool HasTarChecksum(ReadOnlySpan<byte> header)
    {
        var checksum = ParseOctal(header.Slice(148, 8));
        var unsignedSum = 8 * 32;
        var signedSum = unsignedSum;
        for (var index = 0; index < HeaderSize; index++)
        {
            if (index is >= 148 and < 156) continue;
            unsignedSum += header[index];
            signedSum += unchecked((sbyte)header[index]);
        }
        return checksum == unsignedSum || checksum == signedSum;
    }

    private static long ParseOctal(ReadOnlySpan<byte> field)
    {
        long value = 0;
        foreach (var digit in field)
        {
            if (digit is 0 or 32) continue;
            if (digit is < (byte)'0' or > (byte)'7') return -1;
            value = value * 8 + digit - '0';
        }
        return value;
    }

    private static void CheckZipCount(Stream source)
    {
        var tail = new byte[(int)Math.Min(source.Length, 65_557)];
        source.Position = source.Length - tail.Length;
        source.ReadExactly(tail);
        var end = tail.AsSpan(0, Math.Max(0, tail.Length - 18)).LastIndexOf("PK\x05\x06"u8);
        if (end < 0 || tail.Length - end < 22) throw new InvalidDataException();
        var footer = tail.AsSpan(end);
        ulong count = BinaryPrimitives.ReadUInt16LittleEndian(footer[10..]);
        ulong directorySize = BinaryPrimitives.ReadUInt32LittleEndian(footer[12..]);
        ulong directoryOffset = BinaryPrimitives.ReadUInt32LittleEndian(footer[16..]);
        var directoryEnd = source.Length - tail.Length + end;
        if (count == ushort.MaxValue || directoryOffset == uint.MaxValue || BinaryPrimitives.ReadUInt16LittleEndian(footer[4..]) == ushort.MaxValue)
        {
            if (directoryEnd < 20) throw new InvalidDataException();
            Span<byte> locator = stackalloc byte[20];
            source.Position = directoryEnd - locator.Length;
            source.ReadExactly(locator);
            if (locator.StartsWith("PK\x06\x07"u8))
            {
                var offset = BinaryPrimitives.ReadInt64LittleEndian(locator[8..]);
                if (offset < 0 || offset > source.Length - 56) throw new InvalidDataException();
                Span<byte> record = stackalloc byte[56];
                source.Position = offset;
                source.ReadExactly(record);
                if (!record.StartsWith("PK\x06\x06"u8)) throw new InvalidDataException();
                count = BinaryPrimitives.ReadUInt64LittleEndian(record[32..]);
                directorySize = BinaryPrimitives.ReadUInt64LittleEndian(record[40..]);
                directoryOffset = BinaryPrimitives.ReadUInt64LittleEndian(record[48..]);
                directoryEnd = offset;
            }
        }
        if (count > DirectedWork.EntryLimit) throw new IOException(EntryLimitMessage);
        if (directoryOffset > (ulong)directoryEnd) throw new InvalidDataException();
        if (Math.Max(directorySize, (ulong)directoryEnd - directoryOffset) > 32 * 1024 * 1024) throw new IOException(MetadataLimitMessage);
        source.Position = 0;
    }

    private sealed class ReadGuard(Stream source, long limit, string error, uint? checksum = null, bool guardTarHeaders = false) : Stream
    {
        private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(value =>
        {
            var remainder = (uint)value;
            for (var bit = 0; bit < 8; bit++) remainder = (remainder >> 1) ^ ((remainder & 1) != 0 ? 0xEDB88320u : 0u);
            return remainder;
        }).ToArray();
        private byte[]? prefix;
        private int prefixLength;
        private int prefixPosition;
        private long consumed;
        private uint crc = uint.MaxValue;
        private readonly byte[]? tarHeader = guardTarHeaders ? new byte[HeaderSize] : null;
        private int tarHeaderBytes;
        private long tarPayload;

        public bool HasZeroTarHeader => prefixLength == HeaderSize && prefix!.AsSpan().IndexOfAnyExcept((byte)0) < 0;

        public async Task<ArchiveFormat> Probe(CancellationToken token)
        {
            var header = new byte[HeaderSize];
            prefixLength = await this.ReadAtLeastAsync(header, header.Length, false, token).ConfigureAwait(false);
            prefix = header;
            return Detect(header.AsSpan(0, prefixLength));
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty) return 0;
            if (prefixPosition < prefixLength) return Replay(buffer);
            var count = source.Read(buffer[..ReadSize(buffer.Length)]);
            Check(buffer[..count]);
            return count;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer.IsEmpty) return 0;
            if (prefixPosition < prefixLength) return Replay(buffer.Span);
            var count = await source.ReadAsync(buffer[..ReadSize(buffer.Length)], cancellationToken).ConfigureAwait(false);
            Check(buffer.Span[..count]);
            return count;
        }

        private int Replay(Span<byte> buffer)
        {
            var count = Math.Min(buffer.Length, prefixLength - prefixPosition);
            prefix.AsSpan(prefixPosition, count).CopyTo(buffer);
            prefixPosition += count;
            return count;
        }

        private void Check(ReadOnlySpan<byte> bytes)
        {
            consumed += bytes.Length;
            if (consumed > limit) throw new IOException(error);
            if (tarHeader is not null && !bytes.IsEmpty) CheckTar(bytes);
            if (checksum is not { } expected) return;
            foreach (var value in bytes) crc = (crc >> 8) ^ CrcTable[(crc ^ value) & 0xFF];
            if (bytes.IsEmpty && (consumed != limit || ~crc != expected)) throw new InvalidDataException();
        }

        private int ReadSize(int wanted)
        {
            var bounded = Math.Min(wanted, limit - consumed + 1);
            if (tarHeader is not null) bounded = Math.Min(bounded, tarPayload > 0 ? tarPayload : HeaderSize - tarHeaderBytes);
            return (int)bounded;
        }

        public void SetTarPayloadLength(TarEntry entry)
        {
            if (entry.DataStream is not null)
            {
                var padded = PaddedLength(entry.Length);
                if (padded > limit - consumed) throw new IOException(error);
                tarPayload = padded;
            }
        }

        private void CheckTar(ReadOnlySpan<byte> bytes)
        {
            if (tarPayload > 0) { tarPayload -= bytes.Length; return; }
            bytes.CopyTo(tarHeader.AsSpan(tarHeaderBytes));
            tarHeaderBytes += bytes.Length;
            if (tarHeaderBytes < HeaderSize) return;
            tarHeaderBytes = 0;
            var header = tarHeader.AsSpan();
            if (header.IndexOfAnyExcept((byte)0) < 0) return;
            if (!HasTarChecksum(header)) throw new InvalidDataException();
            if (header[156] is (byte)'x' or (byte)'g' or (byte)'L' or (byte)'K')
            {
                var size = ParseOctal(header.Slice(124, 12));
                if (size is < 0 or > 1024 * 1024) throw new IOException(MetadataLimitMessage);
                tarPayload = PaddedLength(size);
            }
        }

        private static long PaddedLength(long size) => checked((size + HeaderSize - 1) / HeaderSize * HeaderSize);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    public static async Task CopyInput(Stream source, Stream target, ReadOnlyMemory<byte> header, CancellationToken token)
    {
        await target.WriteAsync(header, token).ConfigureAwait(false);
        using var bounded = new ReadGuard(source, InputLimit - header.Length, InputLimitMessage);
        await bounded.CopyToAsync(target, token).ConfigureAwait(false);
        target.Position = 0;
    }
}

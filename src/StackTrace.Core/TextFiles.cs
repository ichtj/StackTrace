using System.Text;

namespace StackTrace.Core;

public sealed class BoundedLines(TextReader reader, bool validateText = false)
{
    public const int Limit = 16 * 1024;
    private readonly char[] buffer = new char[8192];
    private int position;
    private int length;
    public long Consumed { get; private set; }

    public async ValueTask<string?> ReadAsync(CancellationToken token)
    {
        StringBuilder? partial = null;
        var truncated = false;
        while (true)
        {
            if (position == length)
            {
                length = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                position = 0;
                if (length == 0) return partial is null ? null : Finish(partial.ToString(), truncated);
                if (validateText) TextFiles.CheckCharacters(buffer.AsSpan(0, length));
            }
            var newline = Array.IndexOf(buffer, '\n', position, length - position);
            var end = newline < 0 ? length : newline;
            var count = end - position;
            Consumed += count + (newline >= 0 ? 1 : 0);
            if (partial is null && newline >= 0)
            {
                var text = new string(buffer, position, count);
                position = end + 1;
                return Finish(text, false);
            }
            partial ??= new StringBuilder(Math.Min(count, Limit));
            var accepted = Math.Min(count, Limit - partial.Length);
            partial.Append(buffer, position, accepted);
            truncated |= accepted < count;
            position = newline < 0 ? end : end + 1;
            if (newline >= 0) return Finish(partial.ToString(), truncated);
        }
    }

    private static string Finish(string text, bool truncated) => truncated ? text + " 〔行已截断〕" : text.TrimEnd('\r');
}

public sealed class NotTextException(string message) : IOException(message);

public static class TextFiles
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    static TextFiles() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static async Task<StreamReader> OpenAsync(Stream stream, CancellationToken token)
    {
        var prefix = new byte[4096];
        var size = await stream.ReadAtLeastAsync(prefix, prefix.Length, false, token).ConfigureAwait(false);
        var bytes = prefix.AsSpan(0, size);
        int bom = 0;
        Encoding encoding = Utf8;
        if (bytes.StartsWith(new byte[] { 0xFF, 0xFE, 0, 0 })) { encoding = new UTF32Encoding(false, false, true); bom = 4; }
        else if (bytes.StartsWith(new byte[] { 0, 0, 0xFE, 0xFF })) { encoding = new UTF32Encoding(true, false, true); bom = 4; }
        else if (bytes.StartsWith(new byte[] { 0xFF, 0xFE })) { encoding = new UnicodeEncoding(false, false, true); bom = 2; }
        else if (bytes.StartsWith(new byte[] { 0xFE, 0xFF })) { encoding = new UnicodeEncoding(true, false, true); bom = 2; }
        else if (bytes.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) bom = 3;
        else if (bytes.StartsWith(new byte[] { 0x1F, 0x8B }) || bytes.StartsWith(new byte[] { 0x50, 0x4B, 0x03, 0x04 }) ||
                 bytes.StartsWith(new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C }) || bytes.StartsWith("Rar!"u8))
            throw new NotTextException("压缩文件；请先解压再选择文本日志。");
        else if (LooksLikeUtf16(bytes, oddZeros: true)) encoding = new UnicodeEncoding(false, false, true);
        else if (LooksLikeUtf16(bytes, oddZeros: false)) encoding = new UnicodeEncoding(true, false, true);

        try { Probe(encoding, bytes[bom..], size < prefix.Length); }
        catch (DecoderFallbackException) when (encoding == Utf8 && bom == 0)
        {
            encoding = Encoding.GetEncoding("GB18030", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            try { Probe(encoding, bytes, size < prefix.Length); }
            catch (DecoderFallbackException) { throw new NotTextException("无法按 UTF-8、Unicode 或 GB18030 解码。"); }
        }
        return new StreamReader(new PrefixedStream(prefix, bom, size, stream), encoding, false, 8192, leaveOpen: false);
    }

    private static bool LooksLikeUtf16(ReadOnlySpan<byte> bytes, bool oddZeros)
    {
        var pairs = bytes.Length / 2;
        if (pairs < 4) return false;
        var zeros = 0;
        var text = 0;
        for (var index = 0; index < pairs; index++)
        {
            var high = bytes[index * 2 + (oddZeros ? 1 : 0)];
            var low = bytes[index * 2 + (oddZeros ? 0 : 1)];
            if (high == 0) zeros++;
            if (high == 0 && (low is >= 32 and < 127 or 9 or 10 or 13)) text++;
        }
        return zeros * 4 >= pairs * 3 && text * 4 >= pairs * 3;
    }

    public static void CheckCharacters(ReadOnlySpan<char> value)
    {
        foreach (var character in value)
            if (char.IsControl(character) && character is not ('\r' or '\n' or '\t' or '\f' or '\b' or '\u001b'))
                throw new NotTextException("含有不符合文本日志的二进制控制字符。");
    }

    private static void Probe(Encoding encoding, ReadOnlySpan<byte> bytes, bool complete)
    {
        Span<char> characters = stackalloc char[4096];
        var written = encoding.GetDecoder().GetChars(bytes, characters, complete);
        CheckCharacters(characters[..written]);
    }

    private sealed class PrefixedStream(byte[] buffer, int position, int size, Stream tail) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] destination, int offset, int count) => Read(destination.AsSpan(offset, count));
        public override int Read(Span<byte> destination) => position < size ? ReadPrefix(destination) : tail.Read(destination);
        public override ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken = default) =>
            position < size ? ValueTask.FromResult(ReadPrefix(destination.Span)) : tail.ReadAsync(destination, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        private int ReadPrefix(Span<byte> destination)
        {
            var count = Math.Min(destination.Length, size - position);
            buffer.AsSpan(position, count).CopyTo(destination);
            position += count;
            return count;
        }
    }
}

public sealed record ArchiveMember(string Name, int Index);

public sealed record FileAnalysis(string Path, string Origin, int Lines, Finding[] Findings, string? Skipped = null, bool Limited = false, ArchiveMember? Member = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayPath => Member is { } member ? $"{Path} › {member.Name}" : Path;
}

public static class FileAnalyzer
{
    public static async Task<FileAnalysis> AnalyzeAsync(Stream stream, string path, string origin, RuleOptions options,
        CancellationToken token, int maxFindings = 300, long maxCharacters = 512L * 1024 * 1024, ArchiveMember? member = null)
    {
        var engine = new RuleEngine(options, LogScope.Directed, realtime: false);
        var started = DateTimeOffset.Now;
        var results = new Dictionary<Guid, Finding>();
        var lineCount = 0;
        var limited = false;
        var scanLimited = false;
        List<LogLine>? dropBoxPrefix = null;
        Finding? dropBox = null;
        var probeHeader = true;
        try
        {
            using var reader = await TextFiles.OpenAsync(stream, token).ConfigureAwait(false);
            var lines = new BoundedLines(reader, validateText: true);
            while (await lines.ReadAsync(token).ConfigureAwait(false) is { } text)
            {
                if (lines.Consumed > maxCharacters) { scanLimited = true; break; }
                lineCount++;
                var line = new LogLine(lineCount, started, text);
                if (probeHeader && (!string.IsNullOrWhiteSpace(text) || lineCount == DropBoxReports.LeadingLines))
                {
                    probeHeader = false;
                    if (DropBoxReports.StartsWithHeader(text)) dropBoxPrefix = [];
                }
                if (dropBoxPrefix is { } prefix)
                {
                    prefix.Add(line);
                    if (prefix.Count == DropBoxReports.ProbeLines)
                    {
                        dropBox = DropBoxReports.Match(member?.Name ?? path, prefix);
                        dropBoxPrefix = null;
                    }
                }
                if (dropBox is null) Add(engine.Push(line));
            }
            if (dropBoxPrefix is not null) dropBox = DropBoxReports.Match(member?.Name ?? path, dropBoxPrefix);
            if (dropBox is not null)
            {
                var enabled = options.Enabled(RuleCatalog.Get(dropBox.RuleId), LogScope.Directed);
                return new(path, origin, lineCount, enabled && maxFindings > 0 ? [dropBox] : [], Limited: scanLimited || (enabled && maxFindings <= 0), Member: member);
            }
            if (!scanLimited) Add(engine.Tick(started, complete: true));
            return new(path, origin, lineCount, results.Values.ToArray(), Limited: limited || scanLimited, Member: member);
        }
        catch (DecoderFallbackException) { return new(path, origin, 0, [], "无法解码完整文件，可能混有二进制或其他编码。", Member: member); }
        catch (NotTextException error) { return new(path, origin, 0, [], error.Message, Member: member); }

        void Add(IReadOnlyList<Finding> findings)
        {
            foreach (var finding in findings)
            {
                if (results.Count >= maxFindings && !results.ContainsKey(finding.Id)) { limited = true; continue; }
                results[finding.Id] = finding;
            }
        }
    }
}

using System.ComponentModel;
using System.Text;
using StackTrace.Core;

namespace StackTrace.Desktop;

internal sealed class LogPreviewDocument : IAsyncDisposable
{
    public const int PageSize = 16 * 1024;
    private const long MaximumCharacters = 512L * 1024 * 1024;
    private const long MaximumCacheBytes = 2L * 1024 * 1024 * 1024;
    private static readonly SemaphoreSlim LoadSlots = new(3);
    private static long cachedBytes;
    private readonly object gate = new();
    private readonly FileStream cache;
    private readonly CancellationTokenSource lifetime = new();
    private TaskCompletionSource? changed;
    private long length;
    private bool complete;
    private string? problem;
    private long reservedBytes;

    public LogPreviewDocument(InputPath input, string adbPath)
    {
        cache = new(Path.Combine(Path.GetTempPath(), $"stacktrace-preview-{Guid.NewGuid():N}.tmp"), FileMode.CreateNew,
            FileAccess.ReadWrite, FileShare.None, 1, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        Loaded = Task.Run(() => Load(input, adbPath));
    }

    public Task Loaded { get; }
    public (long Length, bool Complete, string? Problem) State
    {
        get { lock (gate) return (length, complete, problem); }
    }

    private async Task Load(InputPath input, string adbPath)
    {
        string? error = null;
        var running = false;
        try
        {
            await LoadSlots.WaitAsync(lifetime.Token).ConfigureAwait(false);
            running = true;
            await DirectedWork.Read(input, adbPath, async (source, token) =>
            {
                using var reader = await TextFiles.OpenAsync(source, token).ConfigureAwait(false);
                var characters = new char[PageSize];
                var bytes = new byte[characters.Length * sizeof(char)];
                var offset = 0L;
                while (await reader.ReadBlockAsync(characters.AsMemory(), token).ConfigureAwait(false) is var count && count > 0)
                {
                    TextFiles.CheckCharacters(characters.AsSpan(0, count));
                    if (offset + count > MaximumCharacters) throw new IOException("文件超过全文读取上限（5.37 亿字符）。");
                    var size = count * sizeof(char);
                    if (Interlocked.Add(ref cachedBytes, size) > MaximumCacheBytes)
                    {
                        Interlocked.Add(ref cachedBytes, -size);
                        throw new IOException("预览临时空间已满（2 GiB）。请关闭部分标签，再重新打开该文件。");
                    }
                    reservedBytes += size;
                    Buffer.BlockCopy(characters, 0, bytes, 0, size);
                    await RandomAccess.WriteAsync(cache.SafeFileHandle, bytes.AsMemory(0, size), offset * sizeof(char), token).ConfigureAwait(false);
                    offset += count;
                    lock (gate) { length = offset; SignalChange(); }
                }
                return true;
            }, lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { error = "读取已取消。"; }
        catch (DecoderFallbackException) { error = "无法解码完整文件，可能混有二进制或其他编码。"; }
        catch (Exception failure) when (IsReadError(failure)) { error = failure.Message; }
        finally
        {
            if (running) LoadSlots.Release();
            lock (gate) { complete = true; problem = error; SignalChange(); }
        }
    }

    public static bool IsReadError(Exception error) => error is IOException or UnauthorizedAccessException or Win32Exception;

    private void SignalChange()
    {
        changed?.TrySetResult();
        changed = null;
    }

    public async Task<string> Read(long offset, int count, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            Task pending;
            lock (gate)
            {
                if (complete || length >= offset + count) { count = (int)Math.Clamp(length - offset, 0, count); break; }
                pending = (changed ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            await pending.WaitAsync(token).ConfigureAwait(false);
        }
        if (count == 0) return "";
        var bytes = new byte[count * sizeof(char)];
        var total = 0;
        while (total < bytes.Length)
        {
            var read = await RandomAccess.ReadAsync(cache.SafeFileHandle, bytes.AsMemory(total), offset * sizeof(char) + total, token).ConfigureAwait(false);
            if (read == 0) throw new IOException("无法读取完整的临时预览内容。");
            total += read;
        }
        var characters = new char[count];
        Buffer.BlockCopy(bytes, 0, characters, 0, bytes.Length);
        return new(characters);
    }

    public async Task<long?> Find(string query, long? current, bool backwards, CancellationToken token)
    {
        if (query.Length == 0) return null;
        if (!backwards)
        {
            var match = await Scan((current ?? -1) + 1, long.MaxValue).ConfigureAwait(false);
            return match ?? (current is { } start ? await Scan(0, start + 1).ConfigureAwait(false) : null);
        }
        if (current is { } previous && await Scan(0, previous).ConfigureAwait(false) is { } earlier) return earlier;
        await Loaded.WaitAsync(token).ConfigureAwait(false);
        return await Scan(current ?? 0, State.Length).ConfigureAwait(false);

        async Task<long?> Scan(long lower, long upper)
        {
            while (lower < upper)
            {
                var start = backwards ? Math.Max(lower, upper - PageSize) : lower;
                var candidates = (int)Math.Min(PageSize, upper - start);
                var text = await Read(start, candidates + query.Length - 1, token).ConfigureAwait(false);
                var index = backwards ? text.LastIndexOf(query, StringComparison.OrdinalIgnoreCase) : text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                if (index >= 0) return start + index;
                if (backwards) upper = start;
                else if (text.Length < candidates + query.Length - 1) break;
                else lower += candidates;
            }
            return null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync().ConfigureAwait(false);
        try { await Loaded.ConfigureAwait(false); }
        finally
        {
            await cache.DisposeAsync().ConfigureAwait(false);
            Interlocked.Add(ref cachedBytes, -reservedBytes);
            lifetime.Dispose();
        }
    }
}

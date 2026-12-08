using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Ports;
using System.Text;
using StackTrace.Core;

namespace StackTrace.Desktop;

internal sealed record CaptureState(string Text, bool Active = false, DateTimeOffset? ConnectedAt = null);
internal sealed record LiveFinding(LogScope Scope, Finding Finding);

internal sealed class CaptureSession
{
    private readonly AppSettings settings;
    private readonly LocalStore store;
    private readonly CancellationTokenSource cancel = new();
    private readonly ConcurrentDictionary<LogScope, CaptureState> states = new();
    private readonly Dictionary<Guid, LiveFinding> pending = [];
    private readonly object gate = new();
    private readonly object archiveGate = new();
    private readonly Dictionary<LogScope, LiveBuffer> buffers;
    private RawArchive? archive;
    private AppSettings runtime;
    private bool disposed;
    private Task[] workers = [];
    private long suppressed;
    private string diskMessage = "";
    private long nextDiskAttempt;

    public CaptureSession(AppSettings settings, LocalStore store)
    {
        this.settings = settings;
        this.store = store;
        runtime = settings;
        buffers = new()
        {
            [LogScope.Serial] = new(settings.BufferMinutes, settings.BufferMb),
            [LogScope.Logcat] = new(settings.BufferMinutes, settings.BufferMb)
        };
    }

    public void Start()
    {
        if (settings.RawEnabled) archive = new RawArchive(store.RawDirectory(settings), settings);
        states[LogScope.Serial] = new(settings.PortName.Length == 0 ? "未选择串口" : "连接中");
        states[LogScope.Logcat] = new(settings.AdbSerial.Length == 0 ? "未绑定设备" : "等待设备");
        workers = [Task.Run(SerialLoop), Task.Run(LogcatLoop), Task.Run(FlushLoop)];
    }

    public CaptureState State(LogScope source) => states.GetValueOrDefault(source, new("未开始"));
    public string DiskMessage => Volatile.Read(ref diskMessage);
    public long Suppressed => Interlocked.Read(ref suppressed);
    public LogLine[] Lines(LogScope source, int limit = int.MaxValue, long? around = null) => buffers[source].Snapshot(limit, around);
    public LiveFinding[] Drain()
    {
        lock (gate)
        {
            var result = pending.Values.ToArray();
            pending.Clear();
            return result;
        }
    }

    public void ApplySettings(AppSettings options)
    {
        lock (archiveGate)
        {
            if (disposed) return;
            var previous = Volatile.Read(ref runtime);
            if (previous.RawEnabled != options.RawEnabled || previous.RawDirectory != options.RawDirectory ||
                previous.RawDays != options.RawDays || previous.RawMb != options.RawMb || previous.SegmentMb != options.SegmentMb)
            {
                DisposeArchive();
                if (options.RawEnabled) archive = new RawArchive(store.RawDirectory(options), options);
            }
            Volatile.Write(ref runtime, options);
        }
    }

    public async Task StopAsync()
    {
        await cancel.CancelAsync();
        try { await Task.WhenAll(workers); }
        catch (OperationCanceledException) { }
        finally
        {
            lock (archiveGate) { disposed = true; DisposeArchive(); }
            cancel.Dispose();
        }
    }

    private void DisposeArchive()
    {
        try { archive?.Dispose(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Volatile.Write(ref diskMessage, error.Message); }
        finally { archive = null; }
    }

    private async Task SerialLoop()
    {
        if (settings.PortName.Length == 0) return;
        var token = cancel.Token;
        var feeder = new Feeder(this, LogScope.Serial, settings.Rules);
        var bytes = new byte[8192];
        var chars = new char[8194];
        var firstAttempt = true;
        while (!token.IsCancellationRequested)
        {
            var connected = false;
            try
            {
                var ports = WindowsPorts.List();
                var matches = settings.PortKey.Length > 0
                    ? ports.Where(port => string.Equals(port.Key, settings.PortKey, StringComparison.OrdinalIgnoreCase)).ToArray()
                    : firstAttempt ? ports.Where(port => port.Name == settings.PortName).ToArray() : [];
                if (matches.Length != 1)
                {
                    State(LogScope.Serial, settings.PortKey.Length == 0 ? "无法确认 USB 位置；请重新选择 COM 口" : "等待原 USB 位置重新接入");
                }
                else
                {
                    var choice = matches[0];
                    using var port = new SerialPort(choice.Name, settings.BaudRate, Enum.Parse<Parity>(settings.Parity), settings.DataBits, Enum.Parse<StopBits>(settings.StopBits))
                    {
                        Handshake = Enum.Parse<Handshake>(settings.FlowControl), ReadTimeout = 350, ReadBufferSize = 64 * 1024,
                        DtrEnable = false, RtsEnable = false
                    };
                    firstAttempt = false;
                    port.Open();
                    connected = true;
                    State(LogScope.Serial, $"{choice.Name} · {settings.BaudRate:N0} baud", true);
                    feeder.Marker($"[串口已连接：{choice.Name}]");
                    var decoder = Encoding.UTF8.GetDecoder();
                    var line = new StringBuilder();
                    var truncated = false;
                    var lastChecked = Environment.TickCount64;
                    while (!token.IsCancellationRequested)
                    {
                        try
                        {
                            var size = port.Read(bytes, 0, bytes.Length);
                            var written = decoder.GetChars(bytes, 0, size, chars, 0, flush: false);
                            for (var index = 0; index < written; index++)
                            {
                                var character = chars[index];
                                if (character == '\n')
                                {
                                    feeder.Line(line.ToString().TrimEnd('\r') + (truncated ? " 〔行已截断〕" : ""));
                                    line.Clear();
                                    truncated = false;
                                }
                                else if (line.Length < BoundedLines.Limit) line.Append(character);
                                else truncated = true;
                            }
                        }
                        catch (TimeoutException) { feeder.Tick(); }
                        if (Environment.TickCount64 - lastChecked > 1500)
                        {
                            lastChecked = Environment.TickCount64;
                            if (!WindowsPorts.List().Any(item => item.Name == choice.Name && (choice.Key.Length == 0 || item.Key == choice.Key)))
                                throw new IOException("USB 适配器已断开或位置变更。");
                        }
                    }
                    if (line.Length > 0) feeder.Marker("[未完成的串口行] " + line);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
            {
                State(LogScope.Serial, Short(error.Message));
                if (connected) feeder.Marker("[串口断开：这段时间存在采集缺口]");
            }
            finally { if (connected) feeder.Reset(); }
            await Task.Delay(1200, token).ConfigureAwait(false);
        }
    }

    private async Task LogcatLoop()
    {
        if (settings.AdbSerial.Length == 0) return;
        var token = cancel.Token;
        var adb = new AdbClient(settings.AdbPath, settings.AdbSerial);
        var feeder = new Feeder(this, LogScope.Logcat, settings.Rules);
        decimal? last = null;
        var seenAtLast = new HashSet<string>(StringComparer.Ordinal);
        while (!token.IsCancellationRequested)
        {
            var attached = false;
            try
            {
                var device = (await adb.Devices(token).ConfigureAwait(false)).FirstOrDefault(item => item.Serial == settings.AdbSerial);
                if (device is not { State: "device" })
                    State(LogScope.Logcat, device is null ? "等待已绑定的 ADB 设备" : $"{device.Serial} · {device.State}");
                else
                {
                    var anchor = await adb.DeviceTime(token).ConfigureAwait(false);
                    var watermark = last <= anchor ? last : null;
                    if (watermark is null) { last = null; seenAtLast.Clear(); }
                    var overlap = seenAtLast.ToHashSet(StringComparer.Ordinal);
                    var start = watermark is { } previous ? Math.Max(previous, anchor - 120m) : anchor - 1m;
                    await adb.Logcat(start, async (stream, readToken) =>
                    {
                        attached = true;
                        State(LogScope.Logcat, $"{device.Serial} · 正在接收", true);
                        feeder.Marker("[Logcat 已接入]");
                        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                        var lines = new BoundedLines(reader);
                        var backfill = true;
                        var skipContinuation = false;
                        while (true)
                        {
                            var read = lines.ReadAsync(readToken).AsTask();
                            while (!read.IsCompleted)
                            {
                                try { await read.WaitAsync(TimeSpan.FromMilliseconds(400), readToken).ConfigureAwait(false); }
                                catch (TimeoutException) { feeder.Tick(); }
                            }
                            if (await read.ConfigureAwait(false) is not { } text) break;
                            if (TryEpoch(text, out var stamp))
                            {
                                backfill = stamp < anchor;
                                skipContinuation = watermark is { } saved && (stamp < saved || stamp == saved && overlap.Contains(text));
                                if (skipContinuation) continue;
                                if (last != stamp) { seenAtLast.Clear(); last = stamp; }
                                if (seenAtLast.Count < 32) seenAtLast.Add(text);
                            }
                            if (!skipContinuation) feeder.Line(text, backfill);
                        }
                        return true;
                    }, token).ConfigureAwait(false);
                    throw new IOException("Logcat 已停止，等待重新接入。");
                }
            }
            catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                State(LogScope.Logcat, Short(error.Message));
                if (attached) feeder.Marker("[Logcat 断开：这段时间可能存在采集缺口]");
            }
            finally { if (attached) feeder.Reset(); }
            await Task.Delay(1500, token).ConfigureAwait(false);
        }
    }

    private async Task FlushLoop()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(cancel.Token).ConfigureAwait(false))
        {
            try { lock (archiveGate) archive?.Flush(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Volatile.Write(ref diskMessage, Short(error.Message)); }
        }
    }

    private LogLine Publish(LogScope source, long sequence, string text, bool backfill, bool actual)
    {
        var line = new LogLine(sequence, DateTimeOffset.Now, text, backfill);
        if (Volatile.Read(ref runtime).RawEnabled && Environment.TickCount64 >= Interlocked.Read(ref nextDiskAttempt))
        {
            try
            {
                lock (archiveGate)
                    if (archive is { } writer) { line = line with { Raw = writer.Append(source, line) }; Volatile.Write(ref diskMessage, ""); }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Volatile.Write(ref diskMessage, Short(error.Message));
                Interlocked.Exchange(ref nextDiskAttempt, Environment.TickCount64 + 10_000);
            }
        }
        buffers[source].Add(line);
        if (actual) lastReceived[source] = line.Time;
        return line;
    }

    private readonly ConcurrentDictionary<LogScope, DateTimeOffset> lastReceived = new();
    internal static bool TryEpoch(string line, out decimal seconds)
    {
        var value = line.AsSpan().TrimStart();
        var delimiter = value.IndexOfAny(' ', '\t');
        seconds = 0;
        return delimiter > 10 && value[..delimiter].Contains('.') &&
            decimal.TryParse(value[..delimiter], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out seconds);
    }
    public DateTimeOffset? LastReceived(LogScope source) => lastReceived.TryGetValue(source, out var value) ? value : null;
    private void State(LogScope source, string text, bool active = false) => states[source] = new(text, active, active ? DateTimeOffset.Now : null);
    private static string Short(string value) => value.Replace('\r', ' ').Replace('\n', ' ').Trim() is var flat && flat.Length > 160 ? flat[..160] + "…" : flat;

    private void Add(LogScope scope, IReadOnlyList<Finding> findings)
    {
        if (findings.Count == 0) return;
        lock (gate)
        {
            foreach (var finding in findings)
            {
                if (pending.Count < 3000 || pending.ContainsKey(finding.Id)) pending[finding.Id] = new(scope, finding);
                else Interlocked.Increment(ref suppressed);
            }
        }
    }

    private sealed class Feeder(CaptureSession owner, LogScope scope, RuleOptions options)
    {
        private RuleOptions selected = options;
        private RuleEngine engine = new(options, scope, realtime: true);
        private long sequence;
        public void Line(string text, bool backfill = false)
        {
            RefreshRules();
            owner.Add(scope, engine.Push(owner.Publish(scope, ++sequence, text, backfill, actual: true)));
        }
        public void Marker(string text) => owner.Publish(scope, ++sequence, text, false, actual: false);
        public void Tick() { RefreshRules(); owner.Add(scope, engine.Tick(DateTimeOffset.Now)); }
        public void Reset() { RefreshRules(); owner.Add(scope, engine.Tick(DateTimeOffset.Now, complete: true)); engine = new RuleEngine(selected, scope, realtime: true); }
        private void RefreshRules()
        {
            var current = Volatile.Read(ref owner.runtime).Rules;
            if (ReferenceEquals(current, selected)) return;
            selected = current;
            engine = new RuleEngine(current, scope, realtime: true);
        }
    }
}

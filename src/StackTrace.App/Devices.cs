using System.Diagnostics;
using System.Globalization;
using System.IO.Ports;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using StackTrace.Core;

namespace StackTrace.Desktop;

public sealed record PortChoice(string Name, string Label, string Key)
{
    public override string ToString() => Label;
}

internal static class WindowsPorts
{
    private static readonly Guid PortsClass = new("4d36e978-e325-11ce-bfc1-08002be10318");
    private static readonly IntPtr Invalid = new(-1);

    public static PortChoice[] List()
    {
        var names = SerialPort.GetPortNames().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new List<PortChoice>();
        var group = PortsClass;
        var handle = SetupDiGetClassDevs(ref group, null, IntPtr.Zero, 2);
        if (handle != Invalid)
        {
            try
            {
                for (uint index = 0; ; index++)
                {
                    var device = new DeviceInfo { Size = Marshal.SizeOf<DeviceInfo>() };
                    if (!SetupDiEnumDeviceInfo(handle, index, ref device)) break;
                    using var key = SetupDiOpenDevRegKey(handle, ref device, 1, 0, 1, 1);
                    if (key.IsInvalid) continue;
                    using var registry = RegistryKey.FromHandle(key);
                    if (registry.GetValue("PortName") is not string name || !names.Remove(name)) continue;
                    var model = Property(handle, ref device, 1);
                    var location = Property(handle, ref device, 0x23);
                    var label = Property(handle, ref device, 12);
                    var instance = new StringBuilder(1024);
                    var identity = !string.IsNullOrEmpty(model) && !string.IsNullOrEmpty(location) ? $"USB|{model}|{location}" : "";
                    var instanceFound = SetupDiGetDeviceInstanceId(handle, ref device, instance, instance.Capacity, out _);
                    if (identity.Length == 0 && instanceFound && !instance.ToString().StartsWith("USB\\", StringComparison.OrdinalIgnoreCase))
                        identity = $"PNP|{instance}";
                    result.Add(new(name, label.Length > 0 ? label : name, identity));
                }
            }
            finally { SetupDiDestroyDeviceInfoList(handle); }
        }
        result.AddRange(names.Select(name => new PortChoice(name, name, "")));
        return result.OrderBy(port => port.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string Property(IntPtr handle, ref DeviceInfo device, uint kind)
    {
        var buffer = new byte[8192];
        return SetupDiGetDeviceRegistryProperty(handle, ref device, kind, out _, buffer, buffer.Length, out var length) && length <= buffer.Length
            ? Encoding.Unicode.GetString(buffer, 0, length).Split('\0')[0] : "";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInfo { public int Size; public Guid Class; public uint Instance; public IntPtr Reserved; }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string? enumerator, IntPtr parent, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr handle, uint index, ref DeviceInfo data);
    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern SafeRegistryHandle SetupDiOpenDevRegKey(IntPtr handle, ref DeviceInfo data, uint scope, uint profile, uint type, uint access);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceRegistryProperty(IntPtr handle, ref DeviceInfo data, uint property, out uint type, byte[] buffer, int size, out int used);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInstanceId(IntPtr handle, ref DeviceInfo data, StringBuilder output, int size, out int used);
    [DllImport("setupapi.dll")]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr handle);
}

public sealed record AdbDevice(string Serial, string State, string Details)
{
    public override string ToString() => Serial.Length == 0 ? State : $"{Serial} · {State}";
}

internal sealed class AdbClient(string executable, string serial = "")
{
    internal static string ResolveExecutable(string configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            return File.Exists(configured) ? Path.GetFullPath(configured) : throw new IOException("指定的 adb.exe 不存在，请在设置中更正或清空路径。");
        var executable = BundledAdb.GetExecutable() ?? Guess();
        return executable.Length > 0 ? executable : throw new IOException("未找到 adb.exe，请在设置中指定路径。");
    }

    private static string Guess()
    {
        var folders = new List<string>();
        foreach (var name in new[] { "ANDROID_HOME", "ANDROID_SDK_ROOT" })
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value) folders.Add(Path.Combine(value, "platform-tools"));
        folders.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries));
        folders.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk", "platform-tools"));
        folders.Add(@"C:\sdk\platform-tools");
        return folders.Select(folder => Path.Combine(folder.Trim('"'), "adb.exe")).FirstOrDefault(File.Exists) ?? "";
    }

    public async Task<AdbDevice[]> Devices(CancellationToken token)
    {
        var text = await Execute(["devices", "-l"], (stream, cancel) => ReadText(stream, 512_000, cancel), token, TimeSpan.FromSeconds(8), selectDevice: false);
        return text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).SkipWhile(line => !line.StartsWith("List of devices", StringComparison.Ordinal)).Skip(1)
            .Select(line => line.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries)).Where(parts => parts.Length >= 2)
            .Select(parts => new AdbDevice(parts[0], parts[1], parts.ElementAtOrDefault(2) ?? "")).ToArray();
    }

    public async Task<decimal> DeviceTime(CancellationToken token)
    {
        var text = await Shell("date +%s.%N", (stream, cancel) => ReadText(stream, 2048, cancel), token, TimeSpan.FromSeconds(8));
        if (decimal.TryParse(text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds)) return seconds;
        var whole = await Shell("date +%s", (stream, cancel) => ReadText(stream, 2048, cancel), token, TimeSpan.FromSeconds(8));
        if (decimal.TryParse(whole.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out seconds)) return seconds + 1;
        throw new IOException("无法读取设备时间，不能区分新输出与补读。");
    }

    public Task Logcat(decimal start, Func<Stream, CancellationToken, Task<bool>> read, CancellationToken token) =>
        Shell("logcat -b main -b system -b crash -b events -v threadtime -v epoch -v usec -T " + Quote(start.ToString("0.000000", CultureInfo.InvariantCulture)), read, token, Timeout.InfiniteTimeSpan);

    public Task<T> ReadFile<T>(string path, Func<Stream, CancellationToken, Task<T>> read, CancellationToken token) =>
        Shell("cat " + Quote(Absolute(path)), read, token, TimeSpan.FromMinutes(10), stopOnReaderCompletion: true);

    public Task<T> ReadRawFile<T>(string path, Func<Stream, CancellationToken, Task<T>> read, CancellationToken token) =>
        Execute(["exec-out", "{ printf 'OK'; cat; } 2>/dev/null < " + Quote(Absolute(path))], async (stream, cancel) =>
        {
            var header = new byte[2];
            if (await stream.ReadAtLeastAsync(header, header.Length, false, cancel).ConfigureAwait(false) != header.Length ||
                !header.AsSpan().SequenceEqual("OK"u8)) throw new IOException("无法读取设备原文件，请确认设备在线且文件仍可访问。");
            return await read(stream, cancel).ConfigureAwait(false);
        }, token, TimeSpan.FromMinutes(10), selectDevice: true, stopOnReaderCompletion: true);

    public Task<string[]> Find(string path, bool directories, bool recursive, int limit, CancellationToken token) =>
        Shell($"find {Quote(Absolute(path).TrimEnd('/') + "/")} -mindepth 1 -maxdepth {(recursive ? 64 : 1)} -type {(directories ? "d" : "f")} -print0",
            async (stream, cancel) => (await ReadText(stream, 8_000_000, cancel)).Split('\0', limit + 2, StringSplitOptions.RemoveEmptyEntries), token, TimeSpan.FromMinutes(1));

    private Task<T> Shell<T>(string command, Func<Stream, CancellationToken, Task<T>> read, CancellationToken token, TimeSpan timeout, bool stopOnReaderCompletion = false) =>
        Execute(["shell", "-T", command], read, token, timeout, true, stopOnReaderCompletion);

    private async Task<T> Execute<T>(string[] arguments, Func<Stream, CancellationToken, Task<T>> read, CancellationToken token, TimeSpan timeout,
        bool selectDevice, bool stopOnReaderCompletion = false)
    {
        if (selectDevice && serial.Length == 0) throw new IOException("尚未绑定 ADB 设备。");
        var path = await Task.Run(() => ResolveExecutable(executable), token).ConfigureAwait(false);
        var start = new ProcessStartInfo(path) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        if (selectDevice) { start.ArgumentList.Add("-s"); start.ArgumentList.Add(serial); }
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (timeout != Timeout.InfiniteTimeSpan) cancel.CancelAfter(timeout);
        using var process = Process.Start(start) ?? throw new IOException("无法启动 ADB。");
        var errorTask = Drain(process.StandardError, cancel.Token);
        try
        {
            var value = await read(process.StandardOutput.BaseStream, cancel.Token).ConfigureAwait(false);
            if (stopOnReaderCompletion)
            {
                using var finishing = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
                finishing.CancelAfter(TimeSpan.FromMilliseconds(350));
                try { await process.WaitForExitAsync(finishing.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { return value; }
            }
            else await process.WaitForExitAsync(cancel.Token).ConfigureAwait(false);
            var error = await errorTask.ConfigureAwait(false);
            if (process.ExitCode != 0) throw new IOException(string.IsNullOrWhiteSpace(error) ? $"ADB 返回状态 {process.ExitCode}。" : error.Trim());
            return value;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new IOException("等待 ADB 或设备响应超时。"); }
        finally
        {
            if (!process.HasExited) { try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } }
            await cancel.CancelAsync().ConfigureAwait(false);
            try { await errorTask.ConfigureAwait(false); } catch (OperationCanceledException) { } catch (IOException) { }
        }
    }

    private static async Task<string> ReadText(Stream stream, int maximum, CancellationToken token)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
        var result = new StringBuilder();
        var buffer = new char[8192];
        while (await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false) is var count && count > 0)
        {
            if (result.Length + count > maximum) throw new IOException("目录清单过大，请选更具体的目录。");
            result.Append(buffer, 0, count);
        }
        return result.ToString();
    }

    private static async Task<string> Drain(TextReader reader, CancellationToken token)
    {
        var result = new StringBuilder();
        var buffer = new char[1024];
        while (await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false) is var count && count > 0)
            if (result.Length < 2048) result.Append(buffer, 0, Math.Min(count, 2048 - result.Length));
        return result.ToString();
    }

    public static string Absolute(string path)
    {
        if (!path.StartsWith('/') || path.Contains('\0') || path.Split('/').Any(segment => segment is ".." or "."))
            throw new IOException("请输入不含 . 或 .. 的设备绝对路径。");
        return path.Length == 1 ? path : path.TrimEnd('/');
    }
    private static string Quote(string value) => "'" + value.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
}

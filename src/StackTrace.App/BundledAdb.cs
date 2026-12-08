using System.Security.Cryptography;

namespace StackTrace.Desktop;

internal static class BundledAdb
{
    private const string ResourcePrefix = "StackTrace.Adb.";
    private static readonly Lazy<Payload?> Bundle = new(ReadManifest);
    private static readonly object Gate = new();
    private static string? prepared;

    public static string? GetExecutable()
    {
        if (Bundle.Value is not { } bundle) return null;
        lock (Gate)
        {
            if (prepared is { } folder && bundle.Files.All(file => File.Exists(Path.Combine(folder, file.Name))))
                return Path.Combine(folder, "adb.exe");

            var cache = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StackTrace", "adb");
            var target = Path.Combine(cache, bundle.Key);
            Directory.CreateDirectory(target);
            foreach (var file in bundle.Files) Extract(file, target);
            prepared = target;
            CleanOldVersions(cache, target);
            return Path.Combine(target, "adb.exe");
        }
    }

    private static Payload? ReadManifest()
    {
        var assembly = typeof(BundledAdb).Assembly;
        var files = new List<PayloadFile>();
        using var version = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var resource in assembly.GetManifestResourceNames().Where(name => name.StartsWith(ResourcePrefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using var stream = assembly.GetManifestResourceStream(resource)!;
            var digest = SHA256.HashData(stream);
            version.AppendData(digest);
            files.Add(new(resource[ResourcePrefix.Length..], digest));
        }
        return files.Count == 0 ? null : new(Convert.ToHexStringLower(version.GetHashAndReset()), files.ToArray());
    }

    private static void Extract(PayloadFile file, string folder)
    {
        var destination = Path.Combine(folder, file.Name);
        if (Matches(destination, file)) return;
        var temporary = Path.Combine(folder, $"{file.Name}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var resource = typeof(BundledAdb).Assembly.GetManifestResourceStream(ResourcePrefix + file.Name)!)
                resource.CopyTo(output);
            try { File.Move(temporary, destination, overwrite: true); }
            catch (IOException) when (Matches(destination, file)) { }
            catch (UnauthorizedAccessException) when (Matches(destination, file)) { }
        }
        finally { TryDelete(temporary); }
    }

    private static bool Matches(string path, PayloadFile file)
    {
        if (!File.Exists(path)) return false;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return SHA256.HashData(stream).AsSpan().SequenceEqual(file.Digest);
    }

    private static void CleanOldVersions(string cache, string current)
    {
        try
        {
            var previous = Directory.EnumerateDirectories(cache).Where(path =>
            {
                var name = Path.GetFileName(path);
                return path != current && name.Length == 64 && name.All(char.IsAsciiHexDigit) &&
                    (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;
            }).OrderByDescending(Directory.GetLastWriteTimeUtc).ToArray();
            var stale = DateTime.UtcNow.AddDays(-7);
            foreach (var folder in previous.Skip(1).Concat(previous.Take(1).Where(path => Directory.GetLastWriteTimeUtc(path) < stale)))
            {
                if (!TryDelete(Path.Combine(folder, "adb.exe"))) continue;
                foreach (var file in Directory.EnumerateFiles(folder)) TryDelete(file);
                try { Directory.Delete(folder); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            foreach (var temporary in Directory.EnumerateFiles(current, "*.tmp").Where(path => File.GetLastWriteTimeUtc(path) < stale)) TryDelete(temporary);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static bool TryDelete(string path)
    {
        try { File.Delete(path); return true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private sealed record Payload(string Key, PayloadFile[] Files);
    private sealed record PayloadFile(string Name, byte[] Digest);
}

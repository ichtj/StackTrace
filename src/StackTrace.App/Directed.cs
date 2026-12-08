using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using StackTrace.Core;

namespace StackTrace.Desktop;

internal sealed record InputPath(string Path, bool Directory, string Serial = "", string? Problem = null, ArchiveMember? Member = null, bool Archive = false)
{
    public bool Remote => Serial.Length != 0;
    public string Origin => Remote ? $"ADB {Serial}" : "本地";
    public bool Container => Directory || Archive;
    public string OuterName => (Remote ? Path.TrimEnd('/').Split('/').Last() : System.IO.Path.GetFileName(Path.TrimEnd('\\', '/'))) is { Length: > 0 } name ? name : Path;
    public string Name => Member is { } member ? Archives.Segments(member.Name).LastOrDefault() ?? member.Name :
        OuterName;
    public string DisplayPath => Member is { } member ? $"{Path} › {member.Name}" : Path;
    public string PathKey => Remote ? Path : Path.ToUpperInvariant();
    public string Kind => Archive ? "压缩包" : Directory ? "文件夹" : "文件";
}

internal sealed class BatchNode(InputPath input) : INotifyPropertyChanged
{
    private bool selected = true;
    public InputPath Input { get; } = input;
    public string Label => Input.Name + ((Input.Problem ?? Warning) is { } problem ? " · " + problem : "");
    public string FullPath => $"{Input.Origin} · {Input.DisplayPath}";
    public int CountNodes() => 1 + Children.Sum(child => child.CountNodes());
    public string? Warning { get; set; }
    public ObservableCollection<BatchNode> Children { get; } = [];
    public bool Selected
    {
        get => selected;
        set
        {
            if (selected == value) return;
            selected = value;
            foreach (var child in Children) child.Selected = value;
            PropertyChanged?.Invoke(this, new(nameof(Selected)));
        }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
    public IEnumerable<InputPath> Leaves()
    {
        if (!Selected) yield break;
        if (!Input.Container || Input.Problem is not null) { yield return Input; yield break; }
        if (Warning is { } warning) yield return Input with { Problem = warning };
        foreach (var child in Children)
            foreach (var item in child.Leaves()) yield return item;
    }
}

internal static class DirectedWork
{
    public const int EntryLimit = 3000;
    private const int FindingLimit = 1500;
    private static readonly SemaphoreSlim RemoteArchiveSlot = new(1);

    public static async Task<BatchNode> Scan(InputPath input, string adbPath, CancellationToken token, int limit = EntryLimit)
    {
        if (input.Problem is not null || input.Member is not null) return new(input);
        var remaining = Math.Max(0, limit - 1);
        if (!input.Directory) return await ScanFile(input).ConfigureAwait(false);
        var root = new BatchNode(input);
        try
        {
            if (!input.Remote) await ScanLocal(root, 0).ConfigureAwait(false);
            else
            {
                var adb = new AdbClient(adbPath, input.Serial);
                var folders = new Dictionary<string, BatchNode>(StringComparer.Ordinal) { [input.Path.TrimEnd('/')] = root };
                var paths = await adb.Find(input.Path, directories: false, recursive: true, limit, token).ConfigureAwait(false);
                foreach (var path in paths)
                {
                    token.ThrowIfCancellationRequested();
                    Reserve();
                    var separator = path.LastIndexOf('/');
                    if (separator < 0) continue;
                    var folder = path[..separator];
                    if (FindParent(folder) is not { } parent) continue;
                    var child = new InputPath(path, false, input.Serial);
                    parent.Children.Add(Archives.HasArchiveSuffix(child.Name) ? await ScanFile(child).ConfigureAwait(false) : new(child));
                }

                BatchNode? FindParent(string path)
                {
                    if (folders.TryGetValue(path, out var found)) return found;
                    var parentIndex = path.LastIndexOf('/');
                    if (parentIndex < 0 || FindParent(path[..parentIndex]) is not { } parent) return null;
                    Reserve();
                    var child = new BatchNode(new(path, true, input.Serial));
                    parent.Children.Add(child);
                    folders[path] = child;
                    return child;
                }
            }
        }
        catch (Exception error) when (ReadError(error) || error is ScanLimitException) { LimitOrProblem(root, error.Message); }
        return root;

        async Task ScanLocal(BatchNode folder, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (depth >= 64) { Reserve(); folder.Children.Add(new(folder.Input with { Problem = "超过目录层级上限。" })); return; }
            try
            {
                foreach (var path in Directory.EnumerateFileSystemEntries(folder.Input.Path))
                {
                    token.ThrowIfCancellationRequested();
                    Reserve();
                    try
                    {
                        var attributes = File.GetAttributes(path);
                        if ((attributes & FileAttributes.ReparsePoint) != 0) { folder.Children.Add(new(new(path, false, Problem: "跳过链接或重解析点。"))); continue; }
                        var directory = (attributes & FileAttributes.Directory) != 0;
                        var entry = new InputPath(path, directory);
                        var child = directory ? new BatchNode(entry) : await ScanFile(entry).ConfigureAwait(false);
                        folder.Children.Add(child);
                        if (directory) await ScanLocal(child, depth + 1).ConfigureAwait(false);
                    }
                    catch (Exception error) when (ReadError(error)) { folder.Children.Add(new(new(path, false, Problem: error.Message))); }
                }
            }
            catch (Exception error) when (ReadError(error)) { LimitOrProblem(folder, error.Message); }
        }

        async Task<BatchNode> ScanFile(InputPath file)
        {
            BatchNode? archive = null;
            try
            {
                await WithArchive(file, adbPath, async (source, format) =>
                {
                    archive = new(file with { Archive = true });
                    var folders = new Dictionary<string, BatchNode>(StringComparer.Ordinal) { [""] = archive };
                    await Archives.Walk(source, format, file.Name, _ => true, (entry, _) =>
                    {
                        var member = entry.Member;
                        var parts = entry.Problem is null ? Archives.Segments(member.Name) : [];
                        var parent = archive;
                        var folderKey = "";
                        for (var index = 0; index < parts.Length - (entry.Directory ? 0 : 1); index++)
                        {
                            folderKey = folderKey.Length == 0 ? parts[index] : folderKey + "/" + parts[index];
                            if (!folders.TryGetValue(folderKey, out var folder))
                            {
                                Reserve();
                                folder = new(file with { Directory = true, Member = new(folderKey, -1) });
                                parent.Children.Add(folder);
                                folders.Add(folderKey, folder);
                            }
                            parent = folder;
                        }
                        if (!entry.Directory || entry.Problem is not null)
                        {
                            Reserve();
                            parent.Children.Add(new(file with { Member = member, Problem = entry.Problem, Archive = entry.Problem == Archives.NestedMessage }));
                        }
                        return Task.CompletedTask;
                    }, verify: false, token).ConfigureAwait(false);
                }, token).ConfigureAwait(false);
                return archive is null ? new(file with { Archive = false }) : archive.Children.Count == 0
                    ? new(file with { Archive = true, Problem = "压缩包内没有可添加的文件。" }) : archive;
            }
            catch (Exception error) when (ReadError(error) || error is ScanLimitException)
            {
                remaining += (archive?.CountNodes() ?? 1) - 1;
                return new(file with { Archive = archive is not null || Archives.HasArchiveSuffix(file.Name), Problem = error.Message });
            }
        }

        void Reserve()
        {
            if (remaining == 0) throw new ScanLimitException();
            remaining--;
        }

        void LimitOrProblem(BatchNode folder, string reason)
        {
            if (remaining > 0) { Reserve(); folder.Children.Add(new(folder.Input with { Problem = reason })); }
            else folder.Warning = reason;
        }
    }

    public static async Task<AnalysisReport> Analyze(InputPath[] inputs, AppSettings settings, IProgress<(int Current, int Total, string Name)> progress, CancellationToken token)
    {
        var files = new FileAnalysis[inputs.Length];
        var completed = 0;
        var findingCount = 0;
        var groups = inputs.Select((input, index) => (Input: input, Index: index))
            .GroupBy(item => (item.Input.Serial, item.Input.PathKey, InArchive: item.Input.Member is not null && item.Input.Problem is null));
        foreach (var group in groups)
        {
            token.ThrowIfCancellationRequested();
            if (!group.Key.InArchive)
            {
                foreach (var (input, index) in group)
                {
                    progress.Report((++completed, inputs.Length, input.Name));
                    try
                    {
                        files[index] = input.Problem is { } reason ? Skipped(input, reason) :
                            await ReadSource(input, settings.AdbPath, (stream, cancel) => AnalyzeFile(input, stream, cancel), token).ConfigureAwait(false);
                    }
                    catch (Exception error) when (ReadError(error)) { files[index] = Skipped(input, error.Message); }
                }
                continue;
            }

            var source = group.First().Input;
            var requested = group.ToLookup(item => item.Input.Member!);
            var archiveFindingStart = findingCount;
            try
            {
                var found = await WithArchive(source, settings.AdbPath, (stream, format) =>
                    Archives.Walk(stream, format, source.OuterName,
                        requested.Contains, async (entry, content) =>
                        {
                            foreach (var (input, index) in requested[entry.Member])
                            {
                                if (files[index] is { } previous) findingCount -= previous.Findings.Length;
                                else progress.Report((++completed, inputs.Length, input.Name));
                                files[index] = content is not null ? await AnalyzeFile(input, content, token).ConfigureAwait(false) :
                                    Skipped(input, entry.Problem ?? "包内条目不再是可读取的文件。");
                            }
                        }, verify: true, token), token).ConfigureAwait(false);
                foreach (var (input, index) in group)
                {
                    if (files[index] is not null) continue;
                    progress.Report((++completed, inputs.Length, input.Name));
                    files[index] = Skipped(input, found ? "原压缩包中找不到此条目，压缩包可能已变更。" : "原文件已不是支持的压缩包。");
                }
            }
            catch (Exception error) when (ReadError(error))
            {
                findingCount = archiveFindingStart;
                foreach (var (input, index) in group)
                {
                    if (files[index] is null) progress.Report((++completed, inputs.Length, input.Name));
                    files[index] = Skipped(input, error.Message);
                }
            }
        }
        var title = inputs.Length == 1 ? inputs[0].Name : $"{inputs.Length} 个日志文件";
        return new(Guid.NewGuid(), DateTimeOffset.Now, "定向分析", title, files);

        async Task<FileAnalysis> AnalyzeFile(InputPath input, Stream stream, CancellationToken cancel)
        {
            var result = await FileAnalyzer.AnalyzeAsync(stream, input.Path, input.Origin, settings.Rules, cancel,
                Math.Min(300, FindingLimit - findingCount), member: input.Member).ConfigureAwait(false);
            findingCount += result.Findings.Length;
            return result;
        }
    }

    public static Task<string> Preview(InputPath item, string adbPath, int first, int count, CancellationToken token) =>
        Read(item, adbPath, async (stream, cancel) =>
        {
            using var reader = await TextFiles.OpenAsync(stream, cancel).ConfigureAwait(false);
            var lines = new BoundedLines(reader);
            var result = new StringBuilder();
            for (var number = 1; number < first + count; number++)
            {
                if (await lines.ReadAsync(cancel).ConfigureAwait(false) is not { } text) break;
                if (number >= first) { TextFiles.CheckCharacters(text); result.AppendLine($"{number,8}  {text}"); }
                if (result.Length > 131072) break;
            }
            return result.Length == 0 ? "所选范围没有可显示的文本。" : result.ToString();
        }, token);

    internal static async Task<T> Read<T>(InputPath item, string adbPath, Func<Stream, CancellationToken, Task<T>> read, CancellationToken token)
    {
        if (item.Member is not { } member) return await ReadSource(item, adbPath, read, token).ConfigureAwait(false);
        var value = default(T);
        string? problem = "原压缩包中找不到此条目，压缩包可能已变更。";
        var found = await WithArchive(item, adbPath, (source, format) =>
            Archives.Walk(source, format, item.OuterName, match => member == match, async (entry, content) =>
            {
                if (entry.Member != member) return;
                problem = entry.Problem ?? (content is null ? "包内条目不再是可读取的文件。" : null);
                if (content is not null) value = await read(content, token).ConfigureAwait(false);
            }, verify: true, token), token).ConfigureAwait(false);
        if (!found || problem is not null) throw new IOException(found ? problem : "原文件已不是支持的压缩包。");
        return value!;
    }

    private static async Task<bool> WithArchive(InputPath input, string adbPath, Func<Stream, ArchiveFormat, Task> visit, CancellationToken token)
    {
        if (!input.Remote)
        {
            await using var source = OpenLocal(input.Path);
            var (format, _) = await Probe(source, input.OuterName, token).ConfigureAwait(false);
            if (format == ArchiveFormat.None) return false;
            source.Position = 0;
            await visit(source, format).ConfigureAwait(false);
            return true;
        }

        await RemoteArchiveSlot.WaitAsync(token).ConfigureAwait(false);
        FileStream? temporary = null;
        try
        {
            var format = await new AdbClient(adbPath, input.Serial).ReadRawFile(input.Path, async (source, cancel) =>
            {
                var (detected, header) = await Probe(source, input.OuterName, cancel).ConfigureAwait(false);
                if (detected == ArchiveFormat.None) return detected;
                temporary = new FileStream(Path.Combine(Path.GetTempPath(), $"stacktrace-archive-{Guid.NewGuid():N}.tmp"), FileMode.CreateNew,
                    FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
                await Archives.CopyInput(source, temporary, header, cancel).ConfigureAwait(false);
                return detected;
            }, token).ConfigureAwait(false);
            if (temporary is null) return false;
            await visit(temporary, format).ConfigureAwait(false);
            return true;
        }
        finally
        {
            try { if (temporary is not null) await temporary.DisposeAsync().ConfigureAwait(false); }
            finally { RemoteArchiveSlot.Release(); }
        }

        static async Task<(ArchiveFormat Format, ReadOnlyMemory<byte> Header)> Probe(Stream stream, string name, CancellationToken token)
        {
            var header = new byte[Archives.HeaderSize];
            var size = await stream.ReadAtLeastAsync(header, header.Length, false, token).ConfigureAwait(false);
            var format = Archives.Detect(header.AsSpan(0, size));
            if (format == ArchiveFormat.None && size == header.Length && name.EndsWith(".tar", StringComparison.OrdinalIgnoreCase) &&
                header.AsSpan().IndexOfAnyExcept((byte)0) < 0) format = ArchiveFormat.Tar;
            return (format, header.AsMemory(0, size));
        }
    }

    private static async Task<T> ReadSource<T>(InputPath item, string adbPath, Func<Stream, CancellationToken, Task<T>> read, CancellationToken token)
    {
        if (item.Remote) return await new AdbClient(adbPath, item.Serial).ReadFile(item.Path, read, token).ConfigureAwait(false);
        await using var stream = OpenLocal(item.Path);
        return await read(stream, token).ConfigureAwait(false);
    }

    private static FileStream OpenLocal(string path) => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.Asynchronous);
    private static bool ReadError(Exception error) => error is IOException or UnauthorizedAccessException or Win32Exception;
    private static FileAnalysis Skipped(InputPath input, string reason) => new(input.Path, input.Origin, 0, [], reason, Member: input.Member);
    private sealed class ScanLimitException() : Exception($"清单达到 {EntryLimit:N0} 项上限，请选择更具体的目录或较小的压缩包。");
}

internal sealed class DeviceBrowser : Window
{
    private readonly AppSettings settings;
    private readonly TextBox path = new();
    private readonly ListBox list = new() { SelectionMode = System.Windows.Controls.SelectionMode.Extended };
    private readonly TextBlock status = new() { Margin = new(0, 7, 0, 7), TextWrapping = TextWrapping.Wrap };
    private readonly CheckBox matches = new() { Content = "只显示匹配的目录", Margin = new(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly CancellationTokenSource close = new();
    private bool busy;
    public InputPath[] Chosen { get; private set; } = [];

    public DeviceBrowser(AppSettings settings, Window owner)
    {
        this.settings = settings;
        Owner = owner;
        Title = $"设备日志 · {settings.AdbSerial}";
        Width = 670;
        Height = 500;
        MinWidth = 450;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var layout = new DockPanel { Margin = new(15) };
        var navigation = new DockPanel { Margin = new(0, 0, 0, 9) };
        var up = Make("上一级", () =>
        {
            var current = path.Text.Trim().TrimEnd('/');
            var separator = current.LastIndexOf('/');
            return Navigate(separator > 0 ? current[..separator] : "/");
        });
        var go = Make("打开路径", () => Navigate(path.Text));
        DockPanel.SetDock(up, Dock.Left); navigation.Children.Add(up);
        DockPanel.SetDock(go, Dock.Right); navigation.Children.Add(go);
        navigation.Children.Add(path);
        DockPanel.SetDock(navigation, Dock.Top); layout.Children.Add(navigation);
        path.Text = settings.DeviceRoot;
        path.KeyDown += async (_, args) => { if (args.Key == System.Windows.Input.Key.Enter) await Navigate(path.Text); };
        matches.IsEnabled = settings.DirectoryKeyword.Length > 0;
        matches.Click += async (_, _) => await ListPath();
        var footer = new DockPanel();
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(matches);
        actions.Children.Add(Make("添加所选", () => { Select(false); return Task.CompletedTask; }));
        actions.Children.Add(Make("添加当前目录", () => { Select(true); return Task.CompletedTask; }));
        DockPanel.SetDock(actions, Dock.Right); footer.Children.Add(actions); footer.Children.Add(status);
        DockPanel.SetDock(footer, Dock.Bottom); layout.Children.Add(footer);
        list.ItemTemplate = (DataTemplate)FindResource("InputRow");
        list.MouseDoubleClick += async (_, _) =>
        {
            if (list.SelectedItem is not BrowserRow { Input.Directory: true } row) return;
            await Navigate(row.Input.Path);
        };
        layout.Children.Add(list);
        Content = layout;
        Loaded += async (_, _) => await ListPath();
        Closed += (_, _) => close.Cancel();
    }

    private static Button Make(string caption, Func<Task> action)
    {
        var button = new Button { Content = caption };
        button.Click += async (_, _) => await action();
        return button;
    }

    private Task Navigate(string destination)
    {
        if (busy) return Task.CompletedTask;
        path.Text = destination;
        matches.IsChecked = false;
        return ListPath();
    }

    private async Task ListPath()
    {
        if (busy) return;
        busy = true;
        matches.IsEnabled = false;
        list.ItemsSource = null;
        status.Text = "正在读取目录…";
        try
        {
            var current = AdbClient.Absolute(path.Text.Trim());
            var adb = new AdbClient(settings.AdbPath, settings.AdbSerial);
            var onlyMatches = matches.IsChecked == true;
            var directories = adb.Find(current, true, false, DirectedWork.EntryLimit, close.Token);
            var files = onlyMatches ? Task.FromResult(Array.Empty<string>()) : adb.Find(current, false, false, DirectedWork.EntryLimit, close.Token);
            await Task.WhenAll(directories, files);
            var rows = directories.Result.Select(name => new InputPath(name, true, settings.AdbSerial))
                .Where(item => !onlyMatches || item.Name.Contains(settings.DirectoryKeyword, StringComparison.OrdinalIgnoreCase))
                .Concat(files.Result.Select(name => new InputPath(name, false, settings.AdbSerial, Archive: Archives.HasArchiveSuffix(name))))
                .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.Name, StringComparer.Ordinal)
                .Take(DirectedWork.EntryLimit).Select(item => new BrowserRow(item)).ToArray();
            list.ItemsSource = rows;
            status.Text = rows.Length > 0 ? $"{rows.Length} 项" : onlyMatches ? "没有匹配的目录" : "此目录为空";
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { status.Text = error.Message; }
        finally
        {
            busy = false;
            matches.IsEnabled = settings.DirectoryKeyword.Length > 0;
        }
    }

    private void Select(bool current)
    {
        if (busy) return;
        try
        {
            Chosen = current ? [new(AdbClient.Absolute(path.Text.Trim()), true, settings.AdbSerial)] : list.SelectedItems.Cast<BrowserRow>().Select(row => row.Input).ToArray();
            if (Chosen.Length > 0) DialogResult = true;
        }
        catch (IOException error) { status.Text = error.Message; }
    }

    internal sealed record BrowserRow(InputPath Input) { public string Label => Input.Name; }
}

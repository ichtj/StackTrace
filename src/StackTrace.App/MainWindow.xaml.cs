using System.ComponentModel;
using System.Drawing;
using System.Globalization;
using System.IO.Ports;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using StackTrace.Core;
using Forms = System.Windows.Forms;

namespace StackTrace.Desktop;

public partial class MainWindow : Window
{
    private readonly LocalStore store;
    private readonly List<BatchNode> inputs = [];
    private readonly HashSet<BatchNode> expandedInputs = [];
    private readonly Dictionary<Guid, EventRow> events = [];
    private readonly Dictionary<Guid, AnalysisReport> awaitingHistory = [];
    private readonly Dictionary<LogScope, LogLine[]> displayed = [];
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(430) };
    private AppSettings settings;
    private CaptureSession? capture;
    private CancellationTokenSource? batch;
    private Forms.NotifyIcon? tray;
    private AnalysisReport? latestBatch;
    private ReportSummary[] history = [];
    private Task? saveTask;
    private DateTimeOffset lastFlush;
    private DateTimeOffset lastBalloon;
    private bool historyBusy;
    private bool refreshBusy;
    private bool stopping;
    private bool closing;
    private bool closeReady;
    private long lastSuppressed;
    private string diskError = "";

    public MainWindow() : this(new LocalStore(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StackTrace"))) { }

    internal MainWindow(LocalStore store)
    {
        this.store = store;
        settings = store.LoadSettings();
        InitializeComponent();
        LoadSettings();
        timer.Tick += Tick;
        timer.Start();
        Loaded += async (_, _) => { await RefreshDevices(); await RefreshHistory(); };
        Closing += OnClosing;
    }

    private async void StartClick(object sender, RoutedEventArgs args)
    {
        if (Active || stopping) return;
        if (settings.PortName.Length == 0 && settings.AdbSerial.Length == 0)
        {
            Pages.SelectedItem = SettingsPage;
            SettingsStatus.Text = "先选择串口或绑定 ADB 设备，再保存设置。";
            return;
        }
        try
        {
            await FlushHistory(force: true);
            capture = new CaptureSession(settings, store);
            capture.Start();
            StartButton.IsEnabled = false;
            StopButton.IsEnabled = true;
            events.Clear();
            RefreshEvents();
            displayed.Clear();
            SerialText.Clear();
            LogcatText.Clear();
            Follow.IsChecked = true;
            diskError = "";
            lastSuppressed = 0;
            Footer.Text = "监控运行中";
        }
        catch (Exception error) { capture = null; Error(error); }
    }

    private async void StopClick(object sender, RoutedEventArgs args) => await StopCapture();

    private async Task StopCapture()
    {
        if (capture is null || stopping) return;
        stopping = true;
        StopButton.IsEnabled = false;
        try
        {
            await capture.StopAsync();
            Consume(capture);
            if (Follow.IsChecked == true) { Paint(LogScope.Serial, capture.Lines(LogScope.Serial, 240)); Paint(LogScope.Logcat, capture.Lines(LogScope.Logcat, 240)); }
            await FlushHistory(force: true);
        }
        catch (Exception error) { Error(error); }
        finally
        {
            stopping = false;
            StartButton.IsEnabled = true;
            SerialStatus.Text = "已停止";
            LogcatStatus.Text = "已停止";
            Footer.Text = "监控已停止 · 缓存仍可查看";
        }
    }

    private bool Active => capture is not null && !StartButton.IsEnabled;

    private async void Tick(object? sender, EventArgs args)
    {
        if (closing) return;
        if (Active && !stopping && capture is { } session)
        {
            SerialStatus.Text = SourceState(session, LogScope.Serial);
            LogcatStatus.Text = SourceState(session, LogScope.Logcat);
            if (Follow.IsChecked == true && Pages.SelectedItem == LivePage)
            {
                Paint(LogScope.Serial, session.Lines(LogScope.Serial, 240));
                Paint(LogScope.Logcat, session.Lines(LogScope.Logcat, 240));
            }
            Consume(session);
            if (session.DiskMessage != diskError) { diskError = session.DiskMessage; Footer.Text = diskError == "" ? "监控运行中" : "原始日志保存失败 · " + diskError; }
            if (session.Suppressed != lastSuppressed) { lastSuppressed = session.Suppressed; Footer.Text = $"事件过于密集，已省略 {lastSuppressed} 次界面更新"; }
        }
        if (DateTimeOffset.Now - lastFlush >= TimeSpan.FromSeconds(2)) await FlushHistory(force: false);
        if (Pages.SelectedItem == HistoryPage && !historyBusy && (DateTimeOffset.Now - historyRefreshed).TotalSeconds >= 8)
            await RefreshHistory();
    }

    private static string SourceState(CaptureSession session, LogScope source)
    {
        var state = session.State(source);
        var last = new[] { session.LastReceived(source), state.ConnectedAt }.Max();
        return state.Active && last is { } time && DateTimeOffset.Now - time > TimeSpan.FromSeconds(8)
            ? $"{state.Text} · 静默 {(int)(DateTimeOffset.Now - time).TotalSeconds}s" : state.Text;
    }

    private void Consume(CaptureSession session)
    {
        var changed = false;
        foreach (var item in session.Drain())
        {
            var first = !events.ContainsKey(item.Finding.Id);
            var row = new EventRow(item.Scope, item.Finding);
            if (first && item.Finding.Severity == Severity.High && !item.Finding.First.Backfill && settings.Notifications && !stopping)
                Notify(row);
            events[item.Finding.Id] = row;
            if (settings.HistoryEnabled && (awaitingHistory.Count < 2500 || awaitingHistory.ContainsKey(row.Finding.Id)))
                awaitingHistory[row.Finding.Id] = ForLive(row);
            changed = true;
        }
        if (!changed) return;
        if (events.Count > 1000)
            foreach (var key in events.Values.OrderByDescending(item => item.Finding.Latest.Time).Skip(1000).Select(item => item.Finding.Id).ToArray()) events.Remove(key);
        RefreshEvents();
    }

    private async Task FlushHistory(bool force)
    {
        if (saveTask is { IsCompleted: false })
        {
            if (!force) return;
            try { await saveTask; } catch (Exception error) { Error(error); }
        }
        lastFlush = DateTimeOffset.Now;
        if (awaitingHistory.Count == 0) return;
        var snapshot = awaitingHistory.Values.ToArray();
        var options = settings;
        awaitingHistory.Clear();
        saveTask = Task.Run(() => { foreach (var report in snapshot) store.SaveReport(report, options); });
        try { await saveTask; }
        catch (Exception error) { Error(error); }
    }

    private void Paint(LogScope source, LogLine[] lines, long? select = null)
    {
        if (select is null && displayed.TryGetValue(source, out var old) && old.LastOrDefault() == lines.LastOrDefault() && old.Length == lines.Length) return;
        var box = Pane(source);
        var text = new StringBuilder();
        var start = 0;
        var length = 0;
        foreach (var line in lines)
        {
            var position = text.Length;
            text.Append($"{line.Number,7}  {line.Time:HH:mm:ss.fff}  {(line.Backfill ? "[补读] " : "")}{line.Text}");
            if (line.Number == select) { start = position; length = text.Length - position; }
            text.AppendLine();
        }
        box.Text = text.ToString();
        displayed[source] = lines;
        if (length != 0)
        {
            box.Focus();
            box.Select(start, length);
            box.ScrollToLine(box.GetLineIndexFromCharacterIndex(start));
        }
        else box.ScrollToEnd();
    }

    private TextBox Pane(LogScope origin) => origin == LogScope.Serial ? SerialText : LogcatText;
    private static string SourceName(LogScope source) => source == LogScope.Serial ? "串口" : "Logcat";
    private void Notify(EventRow row)
    {
        var now = DateTimeOffset.Now;
        if (now - lastBalloon < TimeSpan.FromSeconds(5)) return;
        lastBalloon = now;
        tray ??= new Forms.NotifyIcon { Text = "StackTrace", Icon = SystemIcons.Warning, Visible = true };
        tray.BalloonTipClicked -= TrayClicked;
        tray.BalloonTipClicked += TrayClicked;
        tray.ShowBalloonTip(4500, $"{row.Source} · {row.Finding.Title}", row.Finding.Target.Length == 0 ? "发现一条高等级异常。" : row.Finding.Target, Forms.ToolTipIcon.Warning);
    }

    private void TrayClicked(object? sender, EventArgs args) => Dispatcher.Invoke(() => { WindowState = WindowState.Normal; Activate(); Pages.SelectedItem = LivePage; });
    private void RefreshEvents()
    {
        if (EventsGrid is null || LiveFilter is null) return;
        var selected = (EventsGrid.SelectedItem as EventRow)?.Finding.Id;
        var rows = events.Values.Where(row => LiveFilter.SelectedIndex == 0 || (int)row.Scope + 1 == LiveFilter.SelectedIndex)
            .OrderByDescending(row => row.Finding.Latest.Time).ToArray();
        EventsGrid.ItemsSource = rows;
        EventsGrid.SelectedItem = rows.FirstOrDefault(row => row.Finding.Id == selected);
    }

    private void LiveFilterChanged(object sender, SelectionChangedEventArgs args) => RefreshEvents();
    private void JumpDoubleClick(object sender, MouseButtonEventArgs args) => Jump();
    private void JumpClick(object sender, RoutedEventArgs args) => Jump();
    private void Jump()
    {
        if (EventsGrid.SelectedItem is not EventRow row || capture is null) return;
        var number = row.Finding.Latest.Number;
        var lines = capture.Lines(row.Scope, 160, number);
        Follow.IsChecked = false;
        if (lines.All(line => line.Number != number))
        {
            lines = [row.Finding.Latest];
            Footer.Text = "上下文已离开内存缓存，显示事件保留的证据。";
        }
        Paint(row.Scope, lines, number);
    }

    private void LiveDetailsClick(object sender, RoutedEventArgs args)
    {
        if (EventsGrid.SelectedItem is EventRow row) ShowReport(ForLive(row));
    }

    private static AnalysisReport ForLive(EventRow row) => new(row.Finding.Id, row.Finding.First.Time, row.Source, row.Finding.Title,
        [new(row.Source, row.Source, 0, [row.Finding])]);

    private async void AnalyzeBufferClick(object sender, RoutedEventArgs args)
    {
        if (capture is not { } snapshot) { Footer.Text = "尚无可分析的实时缓存。"; return; }
        var scope = Enum.Parse<LogScope>((string)((Button)sender).Tag);
        var box = Pane(scope);
        LogLine[]? selection = null;
        if (box.SelectionLength > 0 && displayed.TryGetValue(scope, out var shown))
        {
            var first = Math.Max(0, box.GetLineIndexFromCharacterIndex(box.SelectionStart));
            var last = box.GetLineIndexFromCharacterIndex(box.SelectionStart + box.SelectionLength - 1);
            if (last >= first) selection = shown.Skip(first).Take(last - first + 1).ToArray();
        }
        try
        {
            var rules = settings.Rules;
            var title = SourceName(scope) + "回看";
            var report = await Task.Run(() => MakeReadback(scope, title, selection ?? snapshot.Lines(scope), rules, false));
            await Register(report);
            ShowReport(report);
        }
        catch (Exception error) { Error(error); }
    }

    private void ReplayClick(object sender, RoutedEventArgs args)
    {
        var now = DateTimeOffset.Now;
        string[] serial = ["init: Failed to mount /data", "init: Mounted /data successfully", "Buffer I/O error on dev mmcblk0, logical block 42"];
        string[] logcat = ["E AndroidRuntime: FATAL EXCEPTION: main", "E AndroidRuntime: Process: demo.app, PID: 521"];
        var reports = new[] { MakeReadback(LogScope.Serial, "样例串口", serial.Select((text, index) => new LogLine(index + 1, now.AddMilliseconds(index * 50), text)).ToArray(), settings.Rules, true),
            MakeReadback(LogScope.Logcat, "样例 Logcat", logcat.Select((text, index) => new LogLine(index + 1, now.AddMilliseconds(index * 50), text)).ToArray(), settings.Rules, true) };
        ShowReport(new(Guid.NewGuid(), now, "样例回放", "预期：串口存储异常、Logcat 进程崩溃；挂载重试恢复不报警", reports.SelectMany(report => report.Files).ToArray()));
    }

    private static AnalysisReport MakeReadback(LogScope scope, string title, LogLine[] lines, RuleOptions rules, bool live)
    {
        var engine = new RuleEngine(rules, scope, live);
        var findings = new Dictionary<Guid, Finding>();
        var limited = false;
        foreach (var line in lines) Collect(engine.Push(line));
        Collect(engine.Tick(DateTimeOffset.Now, complete: true));
        return new(Guid.NewGuid(), DateTimeOffset.Now, SourceName(scope), title, [new(title, SourceName(scope), lines.Length, findings.Values.ToArray(), Limited: limited)]);

        void Collect(IReadOnlyList<Finding> updates)
        {
            foreach (var finding in updates)
                if (findings.Count < 300 || findings.ContainsKey(finding.Id)) findings[finding.Id] = finding; else limited = true;
        }
    }

    private async void AddFilesClick(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFileDialog { Multiselect = true, Filter = "所有文件|*.*" };
        if (picker.ShowDialog(this) == true) await AddInputs(picker.FileNames.Select(path => new InputPath(path, false)).ToArray());
    }

    private async void AddFolderClick(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFolderDialog { Multiselect = true };
        if (picker.ShowDialog(this) == true) await AddInputs(picker.FolderNames.Select(path => new InputPath(path, true)).ToArray());
    }

    private async void AddDeviceClick(object sender, RoutedEventArgs args)
    {
        if (settings.AdbSerial.Length == 0) { BatchStatus.Text = "请先在设置中绑定 ADB 设备。"; return; }
        var browser = new DeviceBrowser(settings, this);
        if (browser.ShowDialog() == true) await AddInputs(browser.Chosen);
    }

    internal async Task AddInputs(InputPath[] selection)
    {
        await Work(async token =>
        {
            BatchProgress.IsIndeterminate = true;
            var adb = settings.AdbPath;
            var remaining = DirectedWork.EntryLimit - inputs.Sum(node => node.CountNodes());
            var truncated = false;
            foreach (var input in selection)
            {
                token.ThrowIfCancellationRequested();
                if (inputs.Any(node => SelectionKey(node.Input) == SelectionKey(input))) continue;
                if (remaining <= 0) { truncated = true; break; }
                BatchStatus.Text = "正在列出 · " + input.DisplayPath;
                var result = await Task.Run(() => DirectedWork.Scan(input, adb, token, remaining), token);
                inputs.Add(result);
                remaining -= result.CountNodes();
            }
            BatchStatus.Text = truncated ? $"清单达到 {DirectedWork.EntryLimit} 项上限，部分入口未添加。" : $"已添加 {inputs.Count} 个入口；勾选项将纳入分析。";
        }, refreshInputs: true);
    }

    private static (string Serial, string Path, ArchiveMember? Member, string? Problem) SelectionKey(InputPath input) =>
        (input.Serial, input.PathKey, input.Member, input.Problem);

    private void RefreshBatchRows()
    {
        var selected = BatchTree.SelectedItems.Cast<BatchRow>().Select(row => row.Node).ToHashSet();
        var scroll = FindScrollViewer(BatchTree);
        var offset = scroll?.VerticalOffset ?? 0;
        var rows = new List<BatchRow>();
        Append(inputs, 0);
        BatchTree.ItemsSource = rows;
        foreach (var row in rows)
            if (selected.Contains(row.Node)) BatchTree.SelectedItems.Add(row);
        scroll?.ScrollToVerticalOffset(offset);

        void Append(IEnumerable<BatchNode> nodes, int depth)
        {
            foreach (var node in nodes)
            {
                var expanded = expandedInputs.Contains(node);
                rows.Add(new(node, depth, expanded));
                if (expanded) Append(node.Children, depth + 1);
            }
        }

        static ScrollViewer? FindScrollViewer(DependencyObject control)
        {
            if (control is ScrollViewer scrollViewer) return scrollViewer;
            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(control); index++)
                if (FindScrollViewer(VisualTreeHelper.GetChild(control, index)) is { } found) return found;
            return null;
        }
    }

    private void ToggleInputClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: BatchRow row }) return;
        if (!expandedInputs.Remove(row.Node)) expandedInputs.Add(row.Node);
        RefreshBatchRows();
    }

    private void RemoveInputClick(object sender, RoutedEventArgs args) =>
        RemoveInputs(BatchTree.SelectedItems.Cast<BatchRow>().Select(row => row.Node).ToHashSet());

    private void RemoveRowClick(object sender, RoutedEventArgs args)
    {
        if (sender is Button { DataContext: BatchRow row }) RemoveInputs([row.Node]);
    }

    private void RemoveInputs(HashSet<BatchNode> selection)
    {
        if (batch is not null) { BatchStatus.Text = "请等待当前定向任务完成。"; return; }
        if (selection.Count == 0) { BatchStatus.Text = "请选择要移除的行。"; return; }
        var removed = Remove(inputs);
        RefreshBatchRows();
        BatchStatus.Text = $"已从分析清单移除 {removed} 项。";

        int Remove(IList<BatchNode> nodes)
        {
            var count = 0;
            for (var index = nodes.Count - 1; index >= 0; index--)
            {
                var node = nodes[index];
                if (selection.Contains(node)) { nodes.RemoveAt(index); count += Forget(node); }
                else count += Remove(node.Children);
            }
            return count;
        }

        int Forget(BatchNode node)
        {
            expandedInputs.Remove(node);
            return 1 + node.Children.Sum(Forget);
        }
    }

    private void InputNameClick(object sender, MouseButtonEventArgs args)
    {
        if (args.ClickCount != 2 || sender is not Border { DataContext: BatchRow { Node.Input.Container: false } row }) return;
        args.Handled = true;
        OpenInputs([row.Node.Input]);
    }

    private void PreviewClick(object sender, RoutedEventArgs args)
    {
        var selection = BatchTree.SelectedItems.Cast<BatchRow>().ToHashSet();
        OpenInputs(BatchTree.Items.Cast<BatchRow>().Where(row => !row.Node.Input.Container && selection.Contains(row)).Select(row => row.Node.Input).ToArray());
    }

    private void OpenInputs(InputPath[] selection)
    {
        if (selection.Length == 0) { BatchStatus.Text = "请选择要打开的文件。"; return; }
        BatchStatus.Text = FilePreview.Open(selection, settings.AdbPath);
    }

    private async void RunBatchClick(object sender, RoutedEventArgs args)
    {
        var leaves = inputs.SelectMany(root => root.Leaves()).DistinctBy(SelectionKey).Take(DirectedWork.EntryLimit + 1).ToArray();
        if (leaves.Length == 0) { BatchStatus.Text = "请勾选至少一个文件。"; return; }
        if (leaves.Length > DirectedWork.EntryLimit) { BatchStatus.Text = $"一次最多分析 {DirectedWork.EntryLimit} 个文件；请取消部分勾选。"; return; }
        await Work(async token =>
        {
            var options = settings;
            BatchProgress.Maximum = leaves.Length;
            var progress = new Progress<(int Current, int Total, string Name)>(item =>
            { BatchProgress.Value = item.Current; BatchStatus.Text = $"{item.Current}/{item.Total} · {item.Name}"; });
            latestBatch = await Task.Run(() => DirectedWork.Analyze(leaves, options, progress, token), token);
            BatchStatus.Text = $"发现 {latestBatch.Problems} 项异常，跳过 {latestBatch.Skipped} 个文件";
            ShowBatch.IsEnabled = true;
            await Register(latestBatch);
            ShowReport(latestBatch);
        });
    }

    private async Task Work(Func<CancellationToken, Task> job, bool refreshInputs = false)
    {
        if (batch is not null) return;
        using var token = new CancellationTokenSource();
        batch = token;
        RunBatch.IsEnabled = false;
        CancelBatch.IsEnabled = true;
        try { await job(token.Token); }
        catch (OperationCanceledException) { BatchStatus.Text = "任务已取消。"; }
        catch (Exception error) { BatchStatus.Text = error.Message; Error(error); }
        finally
        {
            if (refreshInputs) RefreshBatchRows();
            batch = null; RunBatch.IsEnabled = true; CancelBatch.IsEnabled = false; BatchProgress.IsIndeterminate = false; BatchProgress.Value = 0;
        }
    }

    private void CancelBatchClick(object sender, RoutedEventArgs args) => batch?.Cancel();
    private void ShowBatchClick(object sender, RoutedEventArgs args) { if (latestBatch is not null) ShowReport(latestBatch); }

    private async Task Register(AnalysisReport report)
    {
        if (!settings.HistoryEnabled) return;
        var options = settings;
        try { await Task.Run(() => store.SaveReport(report, options)); }
        catch (Exception error) { Error(error); }
    }

    private DateTimeOffset historyRefreshed;
    private async Task RefreshHistory()
    {
        if (historyBusy) return;
        historyBusy = true;
        var options = settings;
        try
        {
            history = await Task.Run(() => { store.CleanReports(options); return store.ListReports(); });
            historyRefreshed = DateTimeOffset.Now;
            FilterHistory();
        }
        catch (Exception error) { Error(error); }
        finally { historyBusy = false; }
    }

    private void FilterHistory()
    {
        if (HistoryGrid is null || HistoryFilter is null || HistorySearch is null) return;
        var selected = (HistoryGrid.SelectedItem as ReportSummary)?.Id;
        var source = HistoryFilter.SelectedIndex switch { 1 => "串口", 2 => "Logcat", 3 => "定向分析", _ => "" };
        var query = HistorySearch.Text.Trim();
        var rows = history.Where(row => (source == "" || row.Source == source) &&
            (query == "" || $"{row.Time:yyyy-MM-dd HH:mm:ss} {row.Source} {row.Title}".Contains(query, StringComparison.OrdinalIgnoreCase))).ToArray();
        HistoryGrid.ItemsSource = rows;
        HistoryGrid.SelectedItem = rows.FirstOrDefault(row => row.Id == selected);
    }

    private async void PageChanged(object sender, SelectionChangedEventArgs args)
    {
        if (ReferenceEquals(args.Source, Pages) && Pages.SelectedItem == HistoryPage) await RefreshHistory();
    }
    private void HistoryFilterChanged(object sender, SelectionChangedEventArgs args) => FilterHistory();
    private void HistorySearchChanged(object sender, TextChangedEventArgs args) => FilterHistory();
    private async void HistoryRefreshClick(object sender, RoutedEventArgs args) => await RefreshHistory();
    private async void HistoryOpenClick(object sender, RoutedEventArgs args) { if (await OpenSelectedHistory() is { } report) ShowReport(report); }
    private async void HistoryDoubleClick(object sender, MouseButtonEventArgs args) { if (await OpenSelectedHistory() is { } report) ShowReport(report); }

    private async Task<AnalysisReport?> OpenSelectedHistory()
    {
        if (HistoryGrid.SelectedItem is not ReportSummary selected) return null;
        try
        {
            var report = await Task.Run(() => store.LoadReport(selected.Id));
            if (report is null) Footer.Text = "报告已被清理或无法读取。";
            return report;
        }
        catch (Exception error) { Error(error); return null; }
    }

    private async void HistoryRerunClick(object sender, RoutedEventArgs args)
    {
        if (await OpenSelectedHistory() is not { Source: "定向分析" } report) { Footer.Text = "请选择一份定向分析报告。"; return; }
        if (batch is not null) return;
        Pages.SelectedItem = DirectedPage;
        inputs.Clear();
        expandedInputs.Clear();
        await AddInputs(report.Files.Select(ReportPath).OfType<InputPath>().ToArray());
    }

    internal static InputPath? ReportPath(FileAnalysis file) => file.Origin == "本地" ? new(file.Path, false, Member: file.Member)
        : file.Origin.StartsWith("ADB ", StringComparison.Ordinal) ? new(file.Path, false, file.Origin[4..], Member: file.Member) : null;

    private async void HistoryDeleteClick(object sender, RoutedEventArgs args)
    {
        if (HistoryGrid.SelectedItem is not ReportSummary chosen) return;
        if (MessageBox.Show(this, "删除这份报告？原始日志不会被删除。", "删除报告", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try { await Task.Run(() => store.DeleteReport(chosen.Id)); await RefreshHistory(); }
        catch (Exception error) { Error(error); }
    }

    private void ShowReport(AnalysisReport report)
    {
        try { new ReportWindow(report, store, settings, this).Show(); }
        catch (Exception error) { Error(error); }
    }

    private readonly PortChoice unboundPort = new("", "不使用串口", "");
    private readonly AdbDevice unboundAdb = new("", "不使用 ADB", "");
    private PortChoice? pendingPort;
    private AdbDevice? pendingAdb;

    private void LoadSettings()
    {
        Port.ItemsSource = settings.PortName.Length == 0 ? new[] { unboundPort } : [unboundPort, new(settings.PortName, settings.PortName + " · 已配置", settings.PortKey)];
        Port.SelectedIndex = Port.Items.Count - 1;
        AdbDeviceChoice.ItemsSource = settings.AdbSerial.Length == 0 ? new[] { unboundAdb } : [unboundAdb, new(settings.AdbSerial, "已配置", "")];
        AdbDeviceChoice.SelectedIndex = AdbDeviceChoice.Items.Count - 1;
        Baud.Text = settings.BaudRate.ToString(CultureInfo.InvariantCulture);
        DataBits.ItemsSource = new[] { 5, 6, 7, 8 }; DataBits.SelectedItem = settings.DataBits;
        ParityChoice.ItemsSource = Enum.GetNames<Parity>(); ParityChoice.SelectedItem = settings.Parity;
        StopBitsChoice.ItemsSource = new[] { "One", "OnePointFive", "Two" }; StopBitsChoice.SelectedItem = settings.StopBits;
        Flow.ItemsSource = Enum.GetNames<Handshake>(); Flow.SelectedItem = settings.FlowControl;
        AdbPath.Text = settings.AdbPath;
        DevicePath.Text = settings.DeviceRoot;
        DirectoryKeyword.Text = settings.DirectoryKeyword;
        SaveRaw.IsChecked = settings.RawEnabled;
        SaveHistory.IsChecked = settings.HistoryEnabled;
        EnableNotifications.IsChecked = settings.Notifications;
        RawPath.Text = settings.RawDirectory;
        BufferMinutes.Text = settings.BufferMinutes.ToString(); BufferMb.Text = settings.BufferMb.ToString();
        RawDays.Text = settings.RawDays.ToString(); RawMb.Text = settings.RawMb.ToString(); SegmentMb.Text = settings.SegmentMb.ToString();
        HistoryDays.Text = settings.HistoryDays.ToString(); HistoryMb.Text = settings.HistoryMb.ToString();
        RulesGrid.ItemsSource = RuleCatalog.All.Select(rule => new RuleRow(rule, settings.Rules)).ToArray();
        RulesGrid.SelectedIndex = 0;
        CriticalTargets.Text = settings.Rules.CriticalTargets;
        RepeatSeconds.Text = settings.Rules.RepeatSeconds.ToString();
    }

    private void ConnectionClick(object sender, RoutedEventArgs args) => Pages.SelectedItem = SettingsPage;
    private void RuleChanged(object sender, SelectionChangedEventArgs args)
    {
        if (RuleDetail is not null && RulesGrid.SelectedItem is RuleRow row)
            RuleDetail.Text = $"触发：{row.Rule.Trigger}\n不触发：{row.Rule.Exclusion}\n样例：{row.Rule.Example}";
    }

    private async void RefreshDevicesClick(object sender, RoutedEventArgs args) => await RefreshDevices();
    private async Task RefreshDevices()
    {
        if (refreshBusy) return;
        refreshBusy = true;
        pendingPort = Port.SelectedItem as PortChoice;
        pendingAdb = AdbDeviceChoice.SelectedItem as AdbDevice;
        try
        {
            var adb = AdbPath.Text.Trim();
            var ports = await Task.Run(WindowsPorts.List);
            var portChoices = new List<PortChoice> { unboundPort };
            portChoices.AddRange(ports);
            var port = pendingPort is null || pendingPort.Name.Length == 0 ? unboundPort :
                ports.FirstOrDefault(item => pendingPort.Key.Length == 0 ? item.Name == pendingPort.Name : item.Key == pendingPort.Key);
            if (port is null && pendingPort is not null) { port = pendingPort with { Label = pendingPort.Name + " · 未接入原位置" }; portChoices.Add(port); }
            Port.ItemsSource = portChoices;
            Port.SelectedItem = port ?? unboundPort;
            var devices = await new AdbClient(adb).Devices(CancellationToken.None);
            var choices = new List<AdbDevice> { unboundAdb };
            choices.AddRange(devices);
            var selected = pendingAdb is null || pendingAdb.Serial.Length == 0 ? unboundAdb : devices.FirstOrDefault(item => item.Serial == pendingAdb.Serial);
            if (selected is null && pendingAdb is not null) { selected = pendingAdb with { State = "离线 · 已绑定" }; choices.Add(selected); }
            AdbDeviceChoice.ItemsSource = choices;
            AdbDeviceChoice.SelectedItem = selected ?? unboundAdb;
            SettingsStatus.Text = $"发现 {ports.Length} 个串口，{devices.Length} 台 ADB 设备。";
        }
        catch (Exception error) { SettingsStatus.Text = error.Message; }
        finally { refreshBusy = false; }
    }

    private async void PickAdbClick(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFileDialog { Filter = "ADB|adb.exe" };
        if (picker.ShowDialog(this) == true) { AdbPath.Text = picker.FileName; await RefreshDevices(); }
    }
    private void PickRawClick(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFolderDialog();
        if (picker.ShowDialog(this) == true) RawPath.Text = picker.FolderName;
    }

    private async void SaveSettingsClick(object sender, RoutedEventArgs args)
    {
        try
        {
            var adbPath = AdbPath.Text.Trim();
            if (adbPath.Length != 0 && !File.Exists(adbPath)) throw new IOException("指定的 adb.exe 不存在。");
            var raw = RawPath.Text.Trim();
            if (raw.Length != 0 && !Path.IsPathFullyQualified(raw)) throw new IOException("请输入原始日志目录的绝对路径。");
            var port = Port.SelectedItem as PortChoice ?? unboundPort;
            var adb = AdbDeviceChoice.SelectedItem as AdbDevice ?? unboundAdb;
            if (port.Name.Length > 0 && adb.Serial.Length > 0 && (settings.PortKey != port.Key || settings.PortName != port.Name || settings.AdbSerial != adb.Serial) &&
                MessageBox.Show(this, $"确认 {port.Name} 和 {adb.Serial} 是你要一起监控的同一块设备？两路仍独立分析。", "确认设备绑定", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            var options = new AppSettings
            {
                PortName = port.Name, PortKey = port.Key, AdbPath = adbPath, AdbSerial = adb.Serial, RawDirectory = raw,
                BaudRate = Number(Baud, "波特率", 50, 12_000_000), DataBits = (int)(DataBits.SelectedItem ?? 8),
                Parity = ParityChoice.SelectedItem as string ?? "None", StopBits = StopBitsChoice.SelectedItem as string ?? "One", FlowControl = Flow.SelectedItem as string ?? "None",
                DeviceRoot = AdbClient.Absolute(DevicePath.Text.Trim()), DirectoryKeyword = DirectoryKeyword.Text.Trim(), RawEnabled = SaveRaw.IsChecked == true,
                BufferMinutes = Number(BufferMinutes, "回看分钟", 1, 1440), BufferMb = Number(BufferMb, "回看 MB", 1, 256),
                RawDays = Number(RawDays, "原始保留天数", 1, 730), RawMb = Number(RawMb, "原始总 MB", 8, 65536), SegmentMb = Number(SegmentMb, "原始单文件 MB", 1, 1024),
                HistoryEnabled = SaveHistory.IsChecked == true, HistoryDays = Number(HistoryDays, "历史保留天数", 1, 730), HistoryMb = Number(HistoryMb, "历史总 MB", 1, 4096),
                Notifications = EnableNotifications.IsChecked == true, Rules = new() { RepeatSeconds = Number(RepeatSeconds, "重复合并秒数", 1, 600), CriticalTargets = CriticalTargets.Text.Trim() }
            };
            if (options.SegmentMb > options.RawMb / 4) throw new IOException("原始单文件上限不得超过总容量的四分之一。");
            foreach (var row in RulesGrid.Items.Cast<RuleRow>())
            {
                options.Rules.Serial[row.Rule.Id] = row.Serial;
                options.Rules.Logcat[row.Rule.Id] = row.Logcat;
                options.Rules.Directed[row.Rule.Id] = row.Directed;
            }
            var active = Active;
            await Task.Run(() => store.SaveSettings(options));
            if (!options.HistoryEnabled) awaitingHistory.Clear();
            settings = options;
            if (active && !stopping && capture is { } session) await Task.Run(() => session.ApplySettings(options));
            if (!settings.Notifications && tray is not null) { tray.Dispose(); tray = null; }
            await Task.Run(() => store.CleanReports(options));
            SettingsStatus.Text = active ? "已保存；设备绑定和缓存大小将在下次开始监控时生效。" : "已保存。";
        }
        catch (Exception error) { SettingsStatus.Text = error.Message; }
    }

    private static int Number(TextBox box, string label, int minimum, int maximum) => int.TryParse(box.Text, out var value) && value >= minimum && value <= maximum
        ? value : throw new IOException($"{label}须为 {minimum} 至 {maximum} 之间的整数。");

    private void CasesClick(object sender, RoutedEventArgs args)
    {
        try { new CaseWindow(store, this).ShowDialog(); } catch (Exception error) { Error(error); }
    }

    private void Error(Exception error) => Footer.Text = error.Message;

    private async void OnClosing(object? sender, CancelEventArgs args)
    {
        if (closeReady) return;
        args.Cancel = true;
        if (closing) return;
        closing = true;
        timer.Stop();
        batch?.Cancel();
        await FilePreview.CloseAllAsync();
        while (stopping) await Task.Delay(50);
        if (Active) await StopCapture();
        await FlushHistory(force: true);
        tray?.Dispose();
        closeReady = true;
        _ = Dispatcher.BeginInvoke(Close, DispatcherPriority.Normal);
    }

    private sealed record EventRow(LogScope Scope, Finding Finding)
    {
        public string Source => SourceName(Scope);
        public string Time => Finding.Latest.Time.ToString("HH:mm:ss.fff");
        public string Level => Finding.Severity == Severity.High ? "高" : "提示";
    }

    internal sealed record BatchRow(BatchNode Node, int Depth, bool Expanded)
    {
        public Thickness Indent => new(Math.Min(Depth, 12) * 12, 0, 0, 0);
        public Visibility ArrowVisibility => Node.Children.Count > 0 ? Visibility.Visible : Visibility.Hidden;
        public double ArrowAngle => Expanded ? 90 : 0;
    }

    private sealed class RuleRow(Rule rule, RuleOptions options)
    {
        public Rule Rule => rule;
        public bool Serial { get; set; } = options.Enabled(rule, LogScope.Serial);
        public bool Logcat { get; set; } = options.Enabled(rule, LogScope.Logcat);
        public bool Directed { get; set; } = options.Enabled(rule, LogScope.Directed);
    }
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using StackTrace.Core;

namespace StackTrace.Desktop;

internal static class DialogUi
{
    public static Button Button(string text, Action action)
    {
        var button = new Button { Content = text };
        button.Click += (_, _) => action();
        return button;
    }

    public static DataGridTextColumn Column(string title, string field, double width = 0) => new()
    {
        Header = title, Binding = new Binding(field), Width = width > 0 ? new(width) : new(1, DataGridLengthUnitType.Star),
        MinWidth = width > 0 ? Math.Min(width, 65) : 230
    };

    public static void Setup(Window window, Window owner, string title, int width, int height)
    {
        window.Owner = owner;
        window.Title = title;
        window.Width = width;
        window.Height = height;
        window.MinWidth = Math.Min(600, width);
        window.MinHeight = Math.Min(400, height);
        window.WindowStartupLocation = WindowStartupLocation.CenterOwner;
    }

    public static TextBox Detail() => new()
    {
        IsReadOnly = true, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        Padding = new(10), FontFamily = new("Consolas, Microsoft YaHei UI")
    };
}

internal sealed class ReportWindow : Window
{
    private readonly AnalysisReport report;
    private readonly LocalStore store;
    private readonly AppSettings settings;
    private readonly DataGrid rows = new();
    private readonly TextBox detail = DialogUi.Detail();
    private readonly TextBlock status = new() { Margin = new(0, 7, 0, 0), TextWrapping = TextWrapping.Wrap };
    private readonly CheckBox keep = new() { Content = "随报告保存证据片段", Margin = new(1, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
    private readonly CancellationTokenSource close = new();
    private ReviewCase[] cases;
    private bool readingEvidence;

    public ReportWindow(AnalysisReport report, LocalStore store, AppSettings settings, Window owner)
    {
        this.report = report;
        this.store = store;
        this.settings = settings;
        cases = store.Cases();
        DialogUi.Setup(this, owner, $"报告 · {report.Title}", 1010, 650);
        var layout = new DockPanel { Margin = new(14) };
        var header = new TextBlock { Text = $"{report.Source}   ·   {report.Created:yyyy-MM-dd HH:mm:ss}   ·   {report.Problems} 项异常   ·   {report.Skipped} 个跳过", FontSize = 16, Margin = new(0, 0, 0, 10) };
        DockPanel.SetDock(header, Dock.Top); layout.Children.Add(header);
        var tools = new WrapPanel { Margin = new(0, 0, 0, 9) };
        var filter = new ComboBox { SelectedIndex = 0, Width = 112, ItemsSource = new[] { "全部结果", "发现的问题", "跳过的文件", "已读的文件" } };
        tools.Children.Add(filter);
        filter.SelectionChanged += (_, _) => Fill(filter.SelectedIndex);
        tools.Children.Add(DialogUi.Button("重新读取原文", ReadEvidence));
        tools.Children.Add(DialogUi.Button("确认或纠正", Review));
        tools.Children.Add(keep);
        tools.Children.Add(DialogUi.Button("保存报告", Save));
        DockPanel.SetDock(tools, Dock.Top); layout.Children.Add(tools);
        DockPanel.SetDock(status, Dock.Bottom); layout.Children.Add(status);
        var body = new Grid();
        body.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star), MinHeight = 110 });
        body.RowDefinitions.Add(new() { Height = new(8) });
        body.RowDefinitions.Add(new() { Height = new(1, GridUnitType.Star), MinHeight = 100 });
        rows.Columns.Add(DialogUi.Column("状态", nameof(ReportRow.State), 76));
        rows.Columns.Add(DialogUi.Column("发现", nameof(ReportRow.Title), 152));
        rows.Columns.Add(DialogUi.Column("来源", nameof(ReportRow.Origin), 109));
        rows.Columns.Add(DialogUi.Column("文件 / 日志", nameof(ReportRow.Path)));
        rows.Columns.Add(DialogUi.Column("行", nameof(ReportRow.Line), 63));
        rows.SelectionChanged += (_, _) => ShowSelection();
        body.Children.Add(rows);
        var splitter = new GridSplitter { Height = 8, HorizontalAlignment = HorizontalAlignment.Stretch, Background = System.Windows.Media.Brushes.Transparent };
        Grid.SetRow(splitter, 1); body.Children.Add(splitter);
        Grid.SetRow(detail, 2); body.Children.Add(detail);
        layout.Children.Add(body);
        Content = layout;
        Fill(0);
        Closed += (_, _) => close.Cancel();
    }

    private void Fill(int filter)
    {
        var source = report.Files.SelectMany(file => RowsFor(file, filter)).ToArray();
        rows.ItemsSource = source;
        if (source.Length != 0) rows.SelectedIndex = 0;
        else detail.Text = "没有符合当前筛选的结果。";
    }

    private static IEnumerable<ReportRow> RowsFor(FileAnalysis file, int filter)
    {
        if (file.Skipped is not null) { if (filter is 0 or 2) yield return new(file, null); yield break; }
        if (filter == 3 || (filter == 0 && (file.Findings.Length == 0 || file.Limited))) yield return new(file, null);
        if (filter is 0 or 1) foreach (var finding in file.Findings) yield return new(file, finding);
    }

    private void ShowSelection()
    {
        if (rows.SelectedItem is not ReportRow row) { detail.Clear(); return; }
        if (row.Finding is not { } finding)
        {
            detail.Text = $"{row.File.Origin} · {row.File.DisplayPath}\n\n" + (row.File.Skipped is { } reason ? "跳过原因：" + reason :
                $"读取 {row.File.Lines} 行，发现 {row.File.Findings.Length} 项异常。" + (row.File.Limited ? "\n已达到扫描或结果上限，结果不完整。" : ""));
            return;
        }
        var rule = RuleCatalog.Get(finding.RuleId);
        var evidence = finding.First.Text.Length == 0 ? RawArchive.ReadLine(finding.First.Raw) : finding.First.Text;
        var latest = finding.Latest.Text.Length == 0 ? RawArchive.ReadLine(finding.Latest.Raw) : finding.Latest.Text;
        var known = cases.FirstOrDefault(item => item.FindingId != finding.Id && item.Verdict == Verdict.Confirmed && item.RuleId == finding.RuleId &&
            item.Target.Length > 0 && item.Target.Equals(finding.Target, StringComparison.OrdinalIgnoreCase));
        var review = cases.FirstOrDefault(item => item.FindingId == finding.Id);
        var pid = finding.ProcessId is { } processId ? $"（PID: {processId}）" : "";
        detail.Text = $"{finding.Title} · {row.File.Origin}\n{row.File.DisplayPath}\n对象：{(finding.Target.Length == 0 ? "未识别" : finding.Target)}{pid}；出现 {finding.Count} 次\n\n" +
            $"触发：{rule.Trigger}\n不触发：{rule.Exclusion}\n\n判断：{rule.Explanation}\n验证：{rule.NextStep}\n\n" +
            $"首条证据 #{finding.First.Number}：{evidence ?? "未保存或已清理；文件仍可用时可重新读取。"}\n" +
            (finding.First.Number != finding.Latest.Number ? $"最近证据 #{finding.Latest.Number}：{latest ?? "未保存或已清理。"}\n" : "") +
            (review is not null ? $"\n人工复核：{CaseWindow.VerdictName(review.Verdict)} {review.Notes}\n" : "") +
            (known is not null ? $"\n已确认的相似案例（同规则、同对象）：{known.Time:yyyy-MM-dd} {known.Notes}\n相似案例不是本次根因证据。" : "");
    }

    private async void ReadEvidence()
    {
        if (readingEvidence || rows.SelectedItem is not ReportRow row) return;
        var location = row.Finding?.First.Number ?? 1;
        readingEvidence = true;
        try
        {
            if (MainWindow.ReportPath(row.File) is { } input && location < int.MaxValue - 100)
            {
                status.Text = "正在读取原文件…";
                var text = await Task.Run(() => DirectedWork.Preview(input, settings.AdbPath, (int)Math.Max(1, location - 8), 50, close.Token), close.Token);
                if (ReferenceEquals(rows.SelectedItem, row)) { detail.Text += "\n\n当前文件的内容（文件可能已变更）：\n" + text; status.Text = "原文读取完成"; }
            }
            else { ShowSelection(); status.Text = "已显示当前可读取的实时证据。"; }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { status.Text = "原文不可读取 · " + error.Message; }
        finally { readingEvidence = false; }
    }

    private async void Save()
    {
        try
        {
            var withEvidence = keep.IsChecked == true;
            var snapshot = withEvidence ? await Task.Run(() => report with { Files = report.Files.Select(file => file with { Findings = file.Findings.Select(finding => finding with
            {
                First = finding.First with { Text = finding.First.Text.Length == 0 ? RawArchive.ReadLine(finding.First.Raw) ?? "" : finding.First.Text },
                Latest = finding.Latest with { Text = finding.Latest.Text.Length == 0 ? RawArchive.ReadLine(finding.Latest.Raw) ?? "" : finding.Latest.Text }
            }).ToArray() }).ToArray() }) : report;
            await Task.Run(() => store.SaveReport(snapshot, settings, withEvidence));
            status.Text = withEvidence ? "已保存报告及当前可用的证据片段。" : "已保存报告摘要。";
        }
        catch (Exception error) { status.Text = error.Message; }
    }

    private void Review()
    {
        if (rows.SelectedItem is not ReportRow { Finding: { } finding }) return;
        var window = new ReviewWindow(store, finding, cases.FirstOrDefault(item => item.FindingId == finding.Id), this);
        if (window.ShowDialog() == true) { cases = store.Cases(); ShowSelection(); status.Text = "已保存人工复核。"; }
    }

    private sealed record ReportRow(FileAnalysis File, Finding? Finding)
    {
        public string State => File.Skipped is not null ? "已跳过" : Finding is not null ? "发现" : File.Limited ? "已截限" : "已读取";
        public string Title => Finding?.Title ?? File.Skipped ?? (File.Limited ? "扫描或结果达到上限" : "无异常");
        public string Origin => File.Origin;
        public string Path => File.DisplayPath;
        public string Line => Finding?.First.Number.ToString() ?? "";
    }
}

internal sealed class ReviewWindow : Window
{
    public ReviewWindow(LocalStore store, Finding finding, ReviewCase? existing, Window owner)
    {
        DialogUi.Setup(this, owner, $"人工复核 · {finding.Title}", 535, 420);
        var layout = new DockPanel { Margin = new(13) };
        var form = new StackPanel();
        var verdicts = new[] { Verdict.Confirmed, Verdict.FalsePositive, Verdict.Uncertain };
        var verdict = new ComboBox { ItemsSource = verdicts.Select(CaseWindow.VerdictName), Margin = new(0, 3, 0, 12), SelectedIndex = Math.Max(0, Array.IndexOf(verdicts, existing?.Verdict ?? Verdict.Confirmed)) };
        var models = RuleCatalog.All.ToArray();
        var rule = new ComboBox { ItemsSource = models.Select(model => model.Title), Margin = new(0, 3, 0, 12), SelectedIndex = Math.Max(0, Array.FindIndex(models, model => model.Id == (existing?.RuleId ?? finding.RuleId))) };
        var notes = new TextBox { AcceptsReturn = true, MinHeight = 88, TextWrapping = TextWrapping.Wrap, MaxLength = 2000, Text = existing?.Notes ?? "", VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var keep = new CheckBox { Content = "保存此问题的首条证据片段", Margin = new(0, 10, 0, 0), IsChecked = existing?.Evidence is not null };
        form.Children.Add(new TextBlock { Text = "结论" }); form.Children.Add(verdict);
        form.Children.Add(new TextBlock { Text = "异常类别" }); form.Children.Add(rule);
        form.Children.Add(new TextBlock { Text = "说明" }); form.Children.Add(notes); form.Children.Add(keep);
        var status = new TextBlock { Margin = new(0, 7, 0, 0), TextWrapping = TextWrapping.Wrap };
        form.Children.Add(status);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(DialogUi.Button("取消", Close));
        buttons.Children.Add(DialogUi.Button("保存复核", () =>
        {
            try
            {
                var evidence = keep.IsChecked == true ? (finding.First.Text.Length > 0 ? finding.First.Text : existing?.Evidence ?? RawArchive.ReadLine(finding.First.Raw)) : null;
                store.SaveCase(new(finding.Id, models[rule.SelectedIndex].Id, finding.Target, verdicts[verdict.SelectedIndex], notes.Text.Trim(), evidence, DateTimeOffset.Now));
                DialogResult = true;
            }
            catch (Exception error) { status.Text = error.Message; }
        }));
        DockPanel.SetDock(buttons, Dock.Bottom); layout.Children.Add(buttons); layout.Children.Add(form); Content = layout;
    }
}

internal sealed class CaseWindow : Window
{
    public CaseWindow(LocalStore store, Window owner)
    {
        DialogUi.Setup(this, owner, "本地案例", 795, 495);
        var layout = new DockPanel { Margin = new(14) };
        var table = new DataGrid();
        table.Columns.Add(DialogUi.Column("日期", nameof(CaseRow.Time), 130));
        table.Columns.Add(DialogUi.Column("结论", nameof(CaseRow.Verdict), 92));
        table.Columns.Add(DialogUi.Column("类别", nameof(CaseRow.Rule), 112));
        table.Columns.Add(DialogUi.Column("对象", nameof(CaseRow.Target)));
        var detail = DialogUi.Detail(); detail.Height = 119; detail.Margin = new(0, 8, 0, 0);
        table.SelectionChanged += (_, _) => { detail.Text = table.SelectedItem is CaseRow row ? row.Item.Notes + (row.Item.Evidence is { } evidence ? "\n\n证据：" + evidence : "") : ""; };
        var action = DialogUi.Button("删除所选案例", () =>
        {
            if (table.SelectedItem is not CaseRow row || MessageBox.Show(this, "删除这项本地复核？", "删除案例", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            try { store.DeleteCase(row.Item.FindingId); Refresh(); } catch (Exception error) { detail.Text = error.Message; }
        });
        action.HorizontalAlignment = HorizontalAlignment.Left;
        action.Margin = new(0, 0, 0, 8);
        DockPanel.SetDock(action, Dock.Top); layout.Children.Add(action);
        DockPanel.SetDock(detail, Dock.Bottom); layout.Children.Add(detail);
        layout.Children.Add(table); Content = layout;
        Refresh();

        void Refresh() => table.ItemsSource = store.Cases().Select(item => new CaseRow(item)).ToArray();
    }

    internal static string VerdictName(Verdict verdict) => verdict switch { Verdict.Confirmed => "已确认", Verdict.FalsePositive => "误报", Verdict.Uncertain => "暂不确定", _ => "待确认" };
    private sealed record CaseRow(ReviewCase Item)
    {
        public string Time => Item.Time.ToString("yyyy-MM-dd HH:mm");
        public string Verdict => VerdictName(Item.Verdict);
        public string Rule => RuleCatalog.Get(Item.RuleId).Title;
        public string Target => Item.Target;
    }
}

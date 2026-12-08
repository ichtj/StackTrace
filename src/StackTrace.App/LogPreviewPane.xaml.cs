using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace StackTrace.Desktop;

internal partial class LogPreviewPane : UserControl
{
    private const int TabLimit = 128;
    private const int PageSize = LogPreviewDocument.PageSize;
    private readonly ObservableCollection<PreviewTab> tabs = [];
    private readonly List<Task> closingTabs = [];
    private PreviewTab? active;
    private CancellationTokenSource? pageRequest;
    private CancellationTokenSource? searchRequest;
    private bool updating;
    private bool closing;
    private long shownStart;

    public LogPreviewPane()
    {
        InitializeComponent();
        Tabs.ItemsSource = tabs;
    }

    internal string Open(InputPath[] inputs, string adbPath)
    {
        if (closing) return "正在关闭预览。";
        PreviewTab? first = null;
        var limited = false;
        updating = true;
        try
        {
            foreach (var input in inputs)
            {
                var tab = tabs.FirstOrDefault(tab => tab.Input.Serial == input.Serial && tab.Input.PathKey == input.PathKey && tab.Input.Member == input.Member);
                if (tab is null)
                {
                    if (tabs.Count >= TabLimit) { limited = true; continue; }
                    tabs.Add(tab = new(input, adbPath));
                }
                first ??= tab;
            }
            if (first is not null) Tabs.SelectedItem = first;
        }
        finally { updating = false; }
        if (first is not null) Activate(first);
        return limited ? $"最多同时打开 {TabLimit} 个文件，请先关闭部分标签。" : $"预览中有 {tabs.Count} 个文件。";
    }

    private void TabChanged(object sender, SelectionChangedEventArgs args)
    {
        if (args.OriginalSource == Tabs && !updating && !closing) Activate(Tabs.SelectedItem as PreviewTab);
    }

    private void Activate(PreviewTab? tab)
    {
        if (ReferenceEquals(active, tab)) return;
        SaveScroll();
        pageRequest?.Cancel();
        searchRequest?.Cancel();
        active = tab;
        PreviewText.Clear();
        MatchMark.Visibility = Visibility.Collapsed;
        Header.Visibility = Footer.Visibility = tab is null ? Visibility.Collapsed : Visibility.Visible;
        Empty.Visibility = tab is null ? Visibility.Visible : Visibility.Collapsed;
        FindBar.Visibility = tab?.FindVisible == true ? Visibility.Visible : Visibility.Collapsed;
        updating = true;
        FindText.Text = tab?.Query ?? "";
        updating = false;
        if (tab is null) return;
        _ = Dispatcher.BeginInvoke(() => (Tabs.ItemContainerGenerator.ContainerFromItem(tab) as TabItem)?.BringIntoView(), DispatcherPriority.Loaded);
        if (tab.Document is null && tab.Error is null)
        {
            try { tab.Document = new(tab.Input, tab.AdbPath); }
            catch (Exception error) when (LogPreviewDocument.IsReadError(error)) { tab.Error = error.Message; }
            if (tab.Document is { } document) _ = ObserveLoad(tab, document);
        }
        UpdateStatus();
        _ = ShowPage(tab, jump: false, bottom: false);
    }

    private async Task ObserveLoad(PreviewTab tab, LogPreviewDocument document)
    {
        await document.Loaded;
        if (ReferenceEquals(active, tab)) UpdateStatus();
    }

    private void SaveScroll()
    {
        if (active is null || pageRequest is not null) return;
        active.Vertical = PreviewText.VerticalOffset;
        active.Horizontal = PreviewText.HorizontalOffset;
    }

    private async Task ShowPage(PreviewTab tab, bool jump, bool bottom)
    {
        pageRequest?.Cancel();
        using var request = pageRequest = new CancellationTokenSource();
        var pageStart = tab.Page * PageSize;
        try
        {
            if (tab.Document is not { } document) return;
            var first = Math.Max(0, pageStart - 1);
            var skip = (int)(pageStart - first);
            var end = PageSize;
            if (tab.Match is { } match && match >= pageStart && match < pageStart + PageSize)
                end = Math.Max(end, (int)(match - pageStart) + tab.Query.Length);
            var chunk = await document.Read(first, skip + end, request.Token);
            if (chunk.Length == skip + end && (char.IsHighSurrogate(chunk[^1]) || chunk[^1] == '\r'))
            {
                var following = await document.Read(pageStart + end, 1, request.Token);
                if (following.Length > 0 && SplitPair(chunk[^1], following[0])) chunk += following;
            }
            if (request.IsCancellationRequested) return;
            if (skip == 1 && chunk.Length > 1 && SplitPair(chunk[0], chunk[1])) skip++;
            shownStart = first + skip;
            PreviewText.Text = chunk.Length > skip ? chunk[skip..] : "";
            ApplyHighlight(tab, jump);
            PreviewText.UpdateLayout();
            if (jump && PreviewText.SelectionLength > 0 && PreviewText.GetLineIndexFromCharacterIndex(PreviewText.SelectionStart) is >= 0 and var line)
            {
                PreviewText.ScrollToLine(line);
                var position = PreviewText.GetRectFromCharacterIndex(PreviewText.SelectionStart);
                if (!position.IsEmpty && (position.Left < 0 || position.Right > PreviewText.ViewportWidth - 15))
                    PreviewText.ScrollToHorizontalOffset(Math.Max(0, PreviewText.HorizontalOffset + position.Left - 12));
            }
            else
            {
                PreviewText.ScrollToHorizontalOffset(tab.Horizontal);
                PreviewText.ScrollToVerticalOffset(bottom ? PreviewText.ExtentHeight : tab.Vertical);
            }
            _ = Dispatcher.BeginInvoke(MarkMatch, DispatcherPriority.Render);
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (request.IsCancellationRequested) { }
        catch (IOException error) { if (!request.IsCancellationRequested) tab.Error = error.Message; }
        finally
        {
            if (ReferenceEquals(pageRequest, request)) { pageRequest = null; UpdateStatus(); }
        }

        static bool SplitPair(char left, char right) => (left == '\r' && right == '\n') || (char.IsHighSurrogate(left) && char.IsLowSurrogate(right));
    }

    private void ApplyHighlight(PreviewTab tab, bool jump)
    {
        var offset = (tab.Match ?? -1) - shownStart;
        if (offset >= 0 && offset + tab.Query.Length <= PreviewText.Text.Length)
            PreviewText.Select((int)offset, tab.Query.Length);
        else if (jump || PreviewText.SelectionLength > 0) PreviewText.Select(0, 0);
    }

    private void PreviewScrollChanged(object sender, ScrollChangedEventArgs args) => MarkMatch();
    private void PreviewSizeChanged(object sender, SizeChangedEventArgs args) => MarkMatch();

    private void MarkMatch()
    {
        if (MatchMark is null) return;
        MatchMark.Visibility = Visibility.Collapsed;
        if (active is not { Match: { } match } tab || tab.Page != match / PageSize ||
            PreviewText.Template?.FindName("PART_ContentHost", PreviewText) is not ScrollViewer host) return;
        var start = match - shownStart;
        var end = start + tab.Query.Length;
        if (start < 0 || end > PreviewText.Text.Length || end <= start) return;
        var left = PreviewText.GetRectFromCharacterIndex((int)start);
        var right = PreviewText.GetRectFromCharacterIndex((int)end - 1, trailingEdge: true);
        if (left.IsEmpty || right.IsEmpty || Math.Abs(left.Top - right.Top) > 1) return;
        var origin = host.TranslatePoint(new Point(), PreviewText);
        var rectangle = new Rect(new Point(Math.Min(left.Left, right.Right), left.Top), new Point(Math.Max(left.Left, right.Right), left.Bottom));
        rectangle.Intersect(new Rect(origin, new Size(Math.Max(0, host.ViewportWidth), Math.Max(0, host.ViewportHeight))));
        if (rectangle.IsEmpty || rectangle.Width <= 0 || rectangle.Height <= 0) return;
        Canvas.SetLeft(MatchMark, rectangle.Left);
        Canvas.SetTop(MatchMark, rectangle.Top);
        MatchMark.Width = rectangle.Width;
        MatchMark.Height = rectangle.Height;
        MatchMark.Visibility = Visibility.Visible;
    }

    private void UpdateStatus()
    {
        if (active is not { } tab) return;
        var (length, complete, problem) = tab.Document?.State ?? (0L, true, null);
        var error = tab.Error ?? problem;
        Status.Text = error is not null ? $"{(tab.FindStatus == "搜索未完成" ? "搜索未完成" : "读取未完成")}：{error}" :
            tab.FindStatus.Length != 0 ? tab.FindStatus : !complete ? "正在读取全文…" : length == 0 ? "空文件" : "全文已载入";
        PageStatus.Text = length == 0 ? "" : complete ? $"{tab.Page + 1:N0} / {(length - 1) / PageSize + 1:N0} 段" : $"第 {tab.Page + 1:N0} 段";
        PreviousPage.IsEnabled = tab.Page > 0 && pageRequest is null;
        NextPage.IsEnabled = pageRequest is null && tab.Document is not null && (!complete || (tab.Page + 1) * PageSize < length);
    }

    private async Task ChangePage(bool previous)
    {
        if (active is not { Document: { } document } tab || pageRequest is not null) return;
        if (!(previous ? PreviousPage : NextPage).IsEnabled) return;
        var page = tab.Page + (previous ? -1 : 1);
        var offset = page * PageSize;
        if (!previous && document.State.Length <= offset)
        {
            using var request = pageRequest = new CancellationTokenSource();
            try { if ((await document.Read(offset, 1, request.Token)).Length == 0 || request.IsCancellationRequested) return; }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { return; }
            catch (ObjectDisposedException) when (request.IsCancellationRequested) { return; }
            catch (IOException error) { tab.Error = error.Message; return; }
            finally { if (ReferenceEquals(pageRequest, request)) { pageRequest = null; UpdateStatus(); } }
        }
        tab.Page = page;
        tab.Vertical = 0;
        tab.Horizontal = PreviewText.HorizontalOffset;
        await ShowPage(tab, jump: false, bottom: previous);
    }

    private async void PreviousPageClick(object sender, RoutedEventArgs args) => await ChangePage(true);
    private async void NextPageClick(object sender, RoutedEventArgs args) => await ChangePage(false);

    private async void PreviewWheel(object sender, MouseWheelEventArgs args)
    {
        if (args.Delta < 0 && PreviewText.VerticalOffset >= PreviewText.ExtentHeight - PreviewText.ViewportHeight - 1 && NextPage.IsEnabled)
        { args.Handled = true; await ChangePage(false); }
        else if (args.Delta > 0 && PreviewText.VerticalOffset <= 0 && PreviousPage.IsEnabled)
        { args.Handled = true; await ChangePage(true); }
    }

    private async void PaneKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control && active is not null)
        { args.Handled = true; ShowFind(); }
        else if (args.Key == Key.Escape && active?.FindVisible == true)
        { args.Handled = true; HideFind(); }
        else if (args.Key == Key.Enter && FindText.IsKeyboardFocusWithin)
        { args.Handled = true; await Search(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift), debounce: false); }
    }

    private void ShowFindClick(object sender, RoutedEventArgs args) => ShowFind();
    private void HideFindClick(object sender, RoutedEventArgs args) => HideFind();
    private void ShowFind()
    {
        if (active is null) return;
        active.FindVisible = true;
        FindBar.Visibility = Visibility.Visible;
        FindText.Focus();
        FindText.SelectAll();
    }

    private void HideFind()
    {
        if (active is null) return;
        active.FindVisible = false;
        FindBar.Visibility = Visibility.Collapsed;
        PreviewText.Focus();
    }

    private async void FindTextChanged(object sender, TextChangedEventArgs args)
    {
        if (updating || active is not { } tab) return;
        searchRequest?.Cancel();
        tab.Query = FindText.Text;
        tab.Match = null;
        tab.FindStatus = "";
        ApplyHighlight(tab, jump: true);
        MarkMatch();
        UpdateStatus();
        await Search(backwards: false, debounce: true);
    }

    private async void PreviousMatchClick(object sender, RoutedEventArgs args) => await Search(backwards: true, debounce: false);
    private async void NextMatchClick(object sender, RoutedEventArgs args) => await Search(backwards: false, debounce: false);

    private async Task Search(bool backwards, bool debounce)
    {
        if (active is not { Document: { } document, Query.Length: > 0 } tab) return;
        searchRequest?.Cancel();
        using var request = searchRequest = new CancellationTokenSource();
        var token = request.Token;
        var query = tab.Query;
        try
        {
            if (debounce) await Task.Delay(220, token);
            tab.FindStatus = "正在搜索全文…";
            UpdateStatus();
            var current = tab.Match;
            var match = await Task.Run(() => document.Find(query, current, backwards, token), token);
            if (token.IsCancellationRequested) return;
            tab.Match = match;
            tab.FindStatus = match is { } location ? $"匹配位置：{(location + 1).ToString("N0", CultureInfo.CurrentCulture)}" :
                document.State.Problem is null ? "未找到匹配" : "搜索未完成";
            if (match is { } found)
            {
                tab.Page = found / PageSize;
                await ShowPage(tab, jump: true, bottom: false);
            }
            else { ApplyHighlight(tab, jump: true); MarkMatch(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (token.IsCancellationRequested) { }
        catch (IOException error) { if (!token.IsCancellationRequested) tab.Error = error.Message; }
        finally
        {
            if (ReferenceEquals(searchRequest, request))
            {
                searchRequest = null;
                if (token.IsCancellationRequested && tab.FindStatus == "正在搜索全文…") tab.FindStatus = "";
                UpdateStatus();
            }
        }
    }

    private async void CloseTabClick(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: PreviewTab tab } || closing) return;
        var index = tabs.IndexOf(tab);
        if (index < 0) return;
        updating = true;
        var isCurrent = ReferenceEquals(active, tab);
        tabs.RemoveAt(index);
        if (isCurrent) Tabs.SelectedItem = tabs.Count == 0 ? null : tabs[Math.Min(index, tabs.Count - 1)];
        updating = false;
        if (isCurrent) Activate(Tabs.SelectedItem as PreviewTab);
        if (tab.Document is not { } document) return;
        var disposal = document.DisposeAsync().AsTask();
        closingTabs.Add(disposal);
        try { await disposal; }
        finally { closingTabs.Remove(disposal); }
    }

    internal async Task CloseAllAsync()
    {
        closing = true;
        Activate(null);
        await Task.WhenAll(closingTabs.Concat(tabs.Select(tab => tab.Document).OfType<LogPreviewDocument>().Select(document => document.DisposeAsync().AsTask())).ToArray());
        tabs.Clear();
    }

    internal sealed class PreviewTab(InputPath input, string adbPath)
    {
        public InputPath Input { get; } = input;
        public string Name => Input.Name;
        public string FullPath => $"{Input.Origin} · {Input.DisplayPath}";
        public string AdbPath { get; } = adbPath;
        public LogPreviewDocument? Document { get; set; }
        public string? Error { get; set; } = input.Problem;
        public long Page { get; set; }
        public double Vertical { get; set; }
        public double Horizontal { get; set; }
        public bool FindVisible { get; set; }
        public string Query { get; set; } = "";
        public long? Match { get; set; }
        public string FindStatus { get; set; } = "";
    }
}

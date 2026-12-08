using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using StackTrace.Core;
using StackTrace.Desktop;

internal static class VisualSmoke
{
    public static async Task Run(string root, string? screenshots, AppSettings? device)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var app = new App();
                app.InitializeComponent();
                app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                var window = new MainWindow(new LocalStore(root)) { ShowInTaskbar = false, ShowActivated = false };
                window.Loaded += async (_, _) =>
                {
                    try
                    {
                        await window.Dispatcher.InvokeAsync(() => Inspect(window, app, screenshots), DispatcherPriority.ApplicationIdle);
                        await InspectDirected(window, root, screenshots);
                        if (device is not null) await InspectDeviceBrowser(window, device);
                        completion.TrySetResult();
                    }
                    catch (Exception error) { completion.TrySetException(error); }
                    finally { app.Shutdown(); }
                };
                app.Run(window);
            }
            catch (Exception error) { completion.TrySetException(error); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(20));
        if (!thread.Join(TimeSpan.FromSeconds(10))) throw new InvalidOperationException("WPF failed to exit.");
        Console.WriteLine("PASS: actual WPF window, four tabs, and replay report layout");
    }

    private static async Task InspectDirected(MainWindow window, string root, string? screenshots)
    {
        var sample = ArchiveSmoke.CreateZip(Path.Combine(root, "device-export.zip"));
        var large = Path.Combine(root, "diagnostics.log");
        await File.WriteAllTextAsync(large, string.Concat(Enumerable.Repeat("Routine device event received.\r\n", 1700)) + "FIRST-TARGET\r\nsecond target\r\nFIRST-TARGET\r\nEND-OF-LOG");
        ((TabControl)window.FindName("Pages")).SelectedItem = window.FindName("DirectedPage");
        await window.AddInputs([new(sample, false), new(large, false)]);
        var tree = (ListBox)window.FindName("BatchTree");
        window.UpdateLayout();
        var archive = tree.Items.Cast<MainWindow.BatchRow>().Single(row => row.Node.Input.Archive);
        Click(RowButton(archive, "展开或折叠"));
        window.UpdateLayout();
        var folder = tree.Items.Cast<MainWindow.BatchRow>().Single(row => row.Node.Input.Directory);
        Click(RowButton(folder, "展开或折叠"));
        window.UpdateLayout();
        folder = tree.Items.Cast<MainWindow.BatchRow>().Single(row => row.Node == folder.Node);
        var kinds = Descendants(tree).OfType<System.Windows.Shapes.Path>()
            .Where(icon => icon.Data is not null).Select(icon => icon.ToolTip).OfType<string>().Where(kind => kind is "文件夹" or "文件" or "压缩包").ToHashSet(StringComparer.Ordinal);
        if (!kinds.SetEquals(["文件夹", "文件", "压缩包"])) throw new InvalidOperationException("Directed entries must visibly distinguish folder, file, and archive icons.");
        if (screenshots is not null) Save(window, Path.Combine(screenshots, "archive-tree.png"));

        var file = tree.Items.Cast<MainWindow.BatchRow>().Single(row => row.Node.Input.Path == large);
        var members = tree.Items.Cast<MainWindow.BatchRow>().Where(row => row.Node.Input.Member is { Index: >= 0 } && row.Node.Input.Problem is null).ToArray();
        var pane = (LogPreviewPane)window.FindName("FilePreview");
        var tabs = (TabControl)pane.FindName("Tabs");
        var text = (TextBox)pane.FindName("PreviewText");
        var find = (TextBox)pane.FindName("FindText");
        DoubleClickName(folder);
        if (tabs.Items.Count != 0 || tree.Items.Count != 7) throw new InvalidOperationException("Double-clicking a folder must not open it or collapse it.");
        tree.SelectedItems.Clear();
        foreach (var member in members) tree.SelectedItems.Add(member);
        DoubleClickName(members[0]);
        if (tabs.Items.Count != 1 || members.Any(row => !row.Node.Selected)) throw new InvalidOperationException("Double-click must open only the clicked file without changing checkmarks.");
        tree.SelectedItems.Clear();
        var check = Descendants((ListBoxItem)tree.ItemContainerGenerator.ContainerFromItem(file)).OfType<CheckBox>().Single();
        check.SetCurrentValue(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty, false);
        if (tree.SelectedItems.Count != 0 || file.Node.Selected) throw new InvalidOperationException("Analysis checkbox must be independent of row selection.");
        if (tree.SelectionMode != SelectionMode.Extended) throw new InvalidOperationException("Directed rows need native multi-selection.");
        foreach (var row in members.Append(file)) tree.SelectedItems.Add(row);
        var open = Descendants(window).OfType<Button>().Single(button => Equals(button.Content, "预览文件"));
        Click(open);
        var entries = tabs.Items.Cast<LogPreviewPane.PreviewTab>().ToArray();
        if (entries.Length != 3 || entries.Skip(1).Any(entry => entry.Document is not null) || file.Node.Selected)
            throw new InvalidOperationException("Open selected rows must create distinct filename tabs but lazily read only the active file.");
        tabs.SelectedItem = entries.Single(entry => entry.Input.Path == large);
        await WaitUntil(() => text.Text.StartsWith("Routine", StringComparison.Ordinal));
        if (text.Text.Contains("END-OF-LOG", StringComparison.Ordinal)) throw new InvalidOperationException("The opening page must not render full large logs at once.");
        text.ScrollToEnd();
        await WaitUntil(() => text.VerticalOffset >= text.ExtentHeight - text.ViewportHeight - 1);
        text.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120) { RoutedEvent = Mouse.PreviewMouseWheelEvent });
        await WaitUntil(() => ((TextBlock)pane.FindName("PageStatus")).Text.StartsWith("2", StringComparison.Ordinal));
        Click(Descendants(pane).OfType<Button>().Single(button => Equals(AutomationName(button), "查找")));
        find.Text = "first-target";
        await WaitUntil(() => text.SelectedText == "FIRST-TARGET" && text.Text.Contains("END-OF-LOG", StringComparison.Ordinal));
        var first = text.SelectionStart;
        Click(Descendants(pane).OfType<Button>().Single(button => Equals(AutomationName(button), "下一处")));
        await WaitUntil(() => text.SelectionStart > first && text.SelectedText == "FIRST-TARGET");
        Click(Descendants(pane).OfType<Button>().Single(button => Equals(AutomationName(button), "上一处")));
        await WaitUntil(() => text.SelectionStart == first && text.SelectedText == "FIRST-TARGET");
        await WaitUntil(() => ((Border)pane.FindName("MatchMark")).Visibility == Visibility.Visible);
        var scrollPosition = text.VerticalOffset;
        tabs.SelectedItem = entries[0];
        await WaitUntil(() => text.Text.Length != 0);
        if (find.Text.Length != 0) throw new InvalidOperationException("Search terms must not leak across tabs.");
        tabs.SelectedItem = entries.Single(entry => entry.Input.Path == large);
        await WaitUntil(() => text.SelectedText == "FIRST-TARGET" && text.SelectionStart == first);
        if (find.Text != "first-target") throw new InvalidOperationException("Switching back must restore the search query and match.");
        await WaitUntil(() => ((Border)pane.FindName("MatchMark")).Visibility == Visibility.Visible);
        if (Math.Abs(scrollPosition - text.VerticalOffset) > 1) throw new InvalidOperationException("Switching back must preserve the file's scroll position.");
        if (screenshots is not null) Save(window, Path.Combine(screenshots, "directed-full-preview.png"));
        Click(open);
        if (tabs.Items.Count != 3) throw new InvalidOperationException("Reopening the same path and member must not duplicate its tab.");

        Click(RowButton(members[0], "从分析清单移除"));
        if (tree.Items.Cast<MainWindow.BatchRow>().Any(row => row.Node == members[0].Node) || !File.Exists(sample) || folder.Node.Children.Count != 1)
            throw new InvalidOperationException("Row removal must remove just the selected child, not the archive.");
        tree.SelectedItems.Clear();
        foreach (var row in tree.Items.Cast<MainWindow.BatchRow>().Where(row => row.Node == file.Node || row.Node == folder.Node)) tree.SelectedItems.Add(row);
        Click(Descendants(window).OfType<Button>().Single(button => Equals(button.Content, "移除所选")));
        if (tree.Items.Cast<MainWindow.BatchRow>().Any(row => row.Node == file.Node || row.Node == folder.Node || row.Node == members[1].Node) || !File.Exists(large))
            throw new InvalidOperationException("Multi-row removal must remove selected subtrees but not any source files.");
        var close = Descendants(pane).OfType<Button>().First(button => Equals(AutomationName(button), "关闭标签"));
        Click(close);
        if (tabs.Items.Count != 2) throw new InvalidOperationException("Closing a tab must close only that file.");
        await pane.CloseAllAsync();
        Console.WriteLine("PASS: directed UI separates checking and selection, opens multiple distinct tabs, searches unseen text, restores tab state, and removes rows without deleting sources");

        Button RowButton(MainWindow.BatchRow row, string name) => Descendants((ListBoxItem)tree.ItemContainerGenerator.ContainerFromItem(row)).OfType<Button>()
            .Single(button => Equals(AutomationName(button), name));
        void DoubleClickName(MainWindow.BatchRow row)
        {
            var name = Descendants((ListBoxItem)tree.ItemContainerGenerator.ContainerFromItem(row)).OfType<Border>()
                .Single(border => Equals(border.ToolTip, row.Node.FullPath));
            var click = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left) { RoutedEvent = UIElement.MouseLeftButtonDownEvent };
            typeof(MouseButtonEventArgs).GetProperty(nameof(MouseButtonEventArgs.ClickCount))!.GetSetMethod(nonPublic: true)!.Invoke(click, [2]);
            name.RaiseEvent(click);
        }
        static string AutomationName(DependencyObject control) => System.Windows.Automation.AutomationProperties.GetName(control);
        static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        static async Task WaitUntil(Func<bool> check)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!check()) await Task.Delay(20, timeout.Token);
        }
    }

    private static async Task InspectDeviceBrowser(Window owner, AppSettings settings)
    {
        var browser = new DeviceBrowser(settings, owner) { ShowInTaskbar = false, ShowActivated = false };
        var interaction = browser.Dispatcher.InvokeAsync(Interact, DispatcherPriority.ApplicationIdle).Task.Unwrap();
        var accepted = browser.ShowDialog();
        await interaction;
        if (accepted != true || browser.Chosen is not [{ Directory: true } folder] ||
            folder.Serial != settings.AdbSerial || !folder.Path.StartsWith("/sdcard/", StringComparison.Ordinal))
            throw new InvalidOperationException("Selecting an ADB folder must submit that folder for directed analysis.");
        Console.WriteLine("PASS: actual WPF ADB browser lists /sdcard in name order, supports filtering, and submits a selected folder");

        async Task Interact()
        {
            try
            {
                var controls = Descendants(browser).ToArray();
                var entries = controls.OfType<ListBox>().Single();
                var matches = controls.OfType<CheckBox>().Single();
                var open = controls.OfType<Button>().Single(button => Equals(button.Content, "打开路径"));
                var add = controls.OfType<Button>().Single(button => Equals(button.Content, "添加所选"));

                await WaitForListing();
                if (matches.IsChecked != false || entries.Items.Count == 0)
                    throw new InvalidOperationException("The ADB browser must show /sdcard entries even when the configured keyword matches none.");
                browser.UpdateLayout();
                if (!Descendants(entries).OfType<System.Windows.Shapes.Path>().Any(icon => icon.Data is not null && Equals(icon.ToolTip, "文件夹")) ||
                    Descendants(entries).OfType<TextBlock>().Any(label => label.Text.StartsWith("目录  ", StringComparison.Ordinal) || label.Text.StartsWith("文件  ", StringComparison.Ordinal)))
                    throw new InvalidOperationException("The ADB browser must display icons without repeated type labels.");

                matches.IsChecked = true;
                matches.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                await WaitForListing();
                if (entries.Items.Count != 0) throw new InvalidOperationException("The explicit keyword filter did not hide non-matching entries.");

                open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitForListing();
                if (matches.IsChecked != false || entries.Items.Count == 0)
                    throw new InvalidOperationException("Opening a typed path must restore the unfiltered list.");

                var rows = entries.Items.Cast<DeviceBrowser.BrowserRow>().ToArray();
                var names = rows.Select(row => row.Label).ToArray();
                if (!names.SequenceEqual(names.Order(StringComparer.OrdinalIgnoreCase).ThenBy(name => name, StringComparer.Ordinal)))
                    throw new InvalidOperationException("ADB folders and files must be listed together in ascending name order.");

                entries.SelectedItem = rows.First(row => row.Input.Directory);
                add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                async Task WaitForListing()
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    while (entries.ItemsSource is null) await Task.Delay(25, timeout.Token);
                }
            }
            finally { if (browser.IsVisible) browser.Close(); }
        }
    }

    private static void Inspect(MainWindow window, Application app, string? screenshots)
    {
        var names = new[] { "实时监控", "定向分析", "历史分析", "设置" };
        if (window.FindName("Pages") is not TabControl tabs || !tabs.Items.Cast<TabItem>().Select(item => item.Header?.ToString()).SequenceEqual(names))
            throw new InvalidOperationException("Missing top-level pages.");
        if (window.FindName("SerialText") is not TextBox serial || !serial.IsVisible || window.FindName("LogcatText") is not TextBox logcat || !logcat.IsVisible || serial.ActualWidth < 300 || logcat.ActualWidth < 300)
            throw new InvalidOperationException("Both live panes must be visible and usable.");
        if (screenshots is { } folder)
        {
            Directory.CreateDirectory(folder);
            for (var index = 0; index < names.Length; index++)
            {
                tabs.SelectedIndex = index;
                window.UpdateLayout();
                Save(window, Path.Combine(folder, $"page-{index + 1}.png"));
            }
            tabs.SelectedIndex = 0;
            window.UpdateLayout();
        }
        var replay = Descendants(window).OfType<Button>().First(control => control.Content?.ToString() == "样例回放");
        replay.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        if (app.Windows.OfType<ReportWindow>().SingleOrDefault() is not { } report) throw new InvalidOperationException("Replay did not populate a report.");
        report.UpdateLayout();
        var items = Descendants(report).OfType<DataGrid>().Single().Items.Count;
        if (items != 2) throw new InvalidOperationException($"Expected two distinct replay findings, received {items}.");
        if (screenshots is not null) Save(report, Path.Combine(screenshots, "sample-report.png"));
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject control)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(control); index++)
        {
            var child = VisualTreeHelper.GetChild(control, index);
            yield return child;
            foreach (var item in Descendants(child)) yield return item;
        }
    }

    private static void Save(Window window, string path)
    {
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(window.ActualWidth), (int)Math.Ceiling(window.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(window);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var output = File.Create(path);
        encoder.Save(output);
    }
}

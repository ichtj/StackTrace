using System.IO;
using System.Text;
using StackTrace.Desktop;

internal static class PreviewSmoke
{
    public static async Task Run(string root)
    {
        const int page = LogPreviewDocument.PageSize;
        const string query = "PrObE-中文";
        var source = Path.Combine(root, "preview-full.log");
        var text = new string('x', page - 3) + query + "\r\n" + new string('y', page * 2) + query + "\r\n尾部😀";
        await File.WriteAllTextAsync(source, text, Encoding.Unicode);
        var before = Directory.GetFiles(Path.GetTempPath(), "stacktrace-preview-*.tmp").ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = timeout.Token;
        await using (var view = new LogPreviewDocument(new(source, false), ""))
        {
            var first = await view.Find("probe-中文", null, backwards: false, token);
            var second = await view.Find(query, first, backwards: false, token);
            Expect(first == page - 3 && second == text.LastIndexOf(query, StringComparison.Ordinal), "full-text search finds cross-page and later matches without truncating long lines");
            Expect(await view.Find(query, second, backwards: true, token) == first &&
                await view.Find(query, first, backwards: true, token) == second &&
                await view.Find(query, second, backwards: false, token) == first, "previous and next full-text results wrap in both directions");
            Expect(await view.Read(text.Length - 4, page, token) == "尾部😀" && view.State == (text.Length, true, null), "full preview preserves Unicode and reaches exact EOF");
            Expect(await view.Find("not-in-log", null, backwards: false, token) is null, "full-text search confirms no match after EOF");
        }
        var mixed = Path.Combine(root, "preview-mixed.log");
        await File.WriteAllTextAsync(mixed, new string('x', page) + "\0not text", Encoding.UTF8);
        await using (var view = new LogPreviewDocument(new(mixed, false), ""))
        {
            Expect(await view.Find("missing", null, backwards: false, token) is null && view.State is (page, true, not null),
                "a late binary section leaves an explicit incomplete-read state");
        }
        Expect(Directory.GetFiles(Path.GetTempPath(), "stacktrace-preview-*.tmp").All(before.Contains), "closed preview snapshots are removed and source files remain intact");
        Expect(await File.ReadAllTextAsync(source, token) == text && File.Exists(mixed), "full previews never modify local source files");
    }

    private static void Expect(bool result, string description)
    {
        if (!result) throw new InvalidOperationException(description);
        Console.WriteLine("PASS: " + description);
    }
}

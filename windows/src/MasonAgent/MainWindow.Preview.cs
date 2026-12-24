using System.Globalization;
using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;

namespace Mason;

/// <summary>
/// The side panel's Preview (rich-replies.md §6): every Open in a reply lands here. A picker lists what this
/// conversation made, then the project's own pages; charts switch between bars, line and table, tables sort, diagrams
/// show their source, and HTML runs in an isolated web view with no network.
/// </summary>
public sealed partial class MainWindow
{
    public sealed record PreviewItem(string Key, string Kind, string Title, string Content)
    {
        public string KindLabel => Kind switch { "chart" => "chart", "table" => "table", "diagram" => "diagram", "html" => "page", _ => Kind };
    }

    /// <summary>The tables, charts, diagrams and pages in these replies, oldest first, each once.</summary>
    internal static List<PreviewItem> PreviewItems(IEnumerable<string> replies)
    {
        var items = new List<PreviewItem>(); var seen = new HashSet<string>();
        foreach (var reply in replies)
            foreach (var block in ChatContent.Blocks(reply))
            {
                PreviewItem? item = null;
                if (block.Kind == "table")
                {
                    int rows;
                    try { rows = RichTables.Parse(block.Text).Rows.Length; } catch (FormatException) { continue; }
                    item = new(BlockKey("table", block.Text), "table", "Table · " + rows + (rows == 1 ? " row" : " rows"), block.Text);
                }
                else if (block.Kind == "code")
                {
                    var fence = RichFence.Parse(block.Info.Length > 0 ? block.Info : block.Language, block.Before);
                    if (fence.Language == "chart" && RichCharts.TryParse(block.Text, out var chart, out _) && chart != null) item = new(BlockKey("chart", block.Text), "chart", chart.Title.Length > 0 ? chart.Title : "Chart", block.Text);
                    else if (fence.Language == "mermaid") item = new(BlockKey("diagram", block.Text), "diagram", DiagramTitle(block.Text), block.Text);
                    else if (fence.Language == "html") item = new(BlockKey("html", block.Text), "html", fence.Path ?? "Page", block.Text);
                }
                if (item != null && seen.Add(item.Key)) items.Add(item);
            }
        return items;
    }

    /// <summary>A chat artifact's heading in Preview: the chart's own title, else what it is.</summary>
    static string PreviewTitle(ChatArtifact artifact) => artifact.Kind switch
    {
        "chart" => RichCharts.TryParse(artifact.Content, out var chart, out _) && chart!.Title.Length > 0 ? chart.Title : "Chart",
        "table" => TableRows(artifact.Content) is int rows ? "Table · " + rows + (rows == 1 ? " row" : " rows") : "Table",
        "diagram" => DiagramTitle(artifact.Content),
        "html" => "Page",
        _ => artifact.Name
    };

    static int? TableRows(string markdown) { try { return RichTables.Parse(markdown).Rows.Length; } catch (FormatException) { return null; } }

    static string DiagramTitle(string source)
    {
        foreach (var line in source.Replace("\r", "").Split('\n'))
        {
            var text = line.Trim();
            if (text.StartsWith("title ", StringComparison.OrdinalIgnoreCase)) return text[6..].Trim();
            if (text.StartsWith("%%", StringComparison.Ordinal) && text.Length > 2) return text[2..].Trim();
        }
        return "Diagram";
    }

    /// <summary>One opened item: a header (title, its switches, Copy image, Save…) over the item drawn large.</summary>
    FrameworkElement VisualPreview(string kind, string title, string content, CancellationToken token)
    {
        var host = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        var heading = new TextBlock { Text = title, FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var header = new Grid { ColumnSpacing = 8, Padding = new Thickness(16, 12, 16, 12) };
        header.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        header.Children.Add(heading);
        void Right(FrameworkElement element) { header.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); Grid.SetColumn(element, header.ColumnDefinitions.Count - 1); element.VerticalAlignment = VerticalAlignment.Center; header.Children.Add(element); }
        Button Quiet(string text, Action act) { var b = new Button { Content = text, Style = Token("MasonQuietButton"), FontSize = 12.5, Height = 28, Padding = new Thickness(10, 0, 10, 0) }; b.Click += (_, _) => act(); return b; }
        (FrameworkElement View, Action<int> Select) Segments(string[] labels, int start, Action<int> chose)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
            var buttons = labels.Select(l => new Button { Content = l, Style = Token("MasonSegmentItem"), MinWidth = 54 }).ToArray();
            void Select(int i) { for (int j = 0; j < buttons.Length; j++) { buttons[j].Style = Token(j == i ? "MasonSegmentSelected" : "MasonSegmentItem"); } }
            for (int i = 0; i < buttons.Length; i++) { int at = i; buttons[i].Click += (_, _) => { Select(at); chose(at); }; row.Children.Add(buttons[i]); }
            Select(start);
            var track = new Border { Child = row, Style = Token("MasonSegmentTrack") };
            AutomationProperties.SetName(track, "View as");
            return (track, Select);
        }
        FrameworkElement Pad(FrameworkElement view) => new ScrollViewer { Content = new Border { Child = view, Padding = new Thickness(16, 4, 16, 16) }, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        try
        {
            switch (kind)
            {
                case "chart":
                {
                    var chart = RichCharts.Parse(content);
                    var table = new RichTable([chart.X.Length > 0 ? "" : "Name", .. chart.Series.Select(s => s.Name)], chart.X.Select((x, i) => (string[])[x, .. chart.Series.Select(s => i < s.Values.Length ? s.Values[i].ToString("0.##", CultureInfo.InvariantCulture) : "")]).ToArray());
                    FrameworkElement drawn = ChartCanvas(chart, 260, chart.Kind is "line" or "area" ? chart.Kind : "bar", Undrawn);
                    var subtitle = new TextBlock { Text = string.Join(" · ", new[] { chart.X.Length > 1 ? chart.X[0] + "–" + chart.X[^1] : "", chart.Unit == "$" ? "US dollars" : chart.Unit == "%" ? "percent" : "" }.Where(s => s.Length > 0)), FontSize = 12, Style = Token("MasonBodySecondary"), Margin = new Thickness(0, 0, 0, 10) };
                    void Show(int at)
                    {
                        drawn = at == 2 ? Rows(table) : ChartCanvas(chart, 260, at == 0 ? "bar" : "line", Undrawn);
                        host.Content = Pad(Stack(subtitle, drawn));
                    }
                    int first = chart.Kind is "line" or "area" ? 1 : 0;
                    if (chart.Kind is "bar" or "line" or "area") Right(Segments(["Bars", "Line", "Table"], first, Show).View);
                    Right(Quiet("Copy image", () => _ = CopyImage(drawn)));
                    Right(Quiet("Save…", () => _ = SaveVisual(RichCharts.Slug(chart.Title.Length > 0 ? chart.Title : "chart"), () => RichCharts.Svg(chart), drawn)));
                    Show(first);
                    break;
                }
                case "table":
                {
                    var table = RichTables.Parse(content);
                    int sortedBy = -1; bool descending = false;
                    void Draw()
                    {
                        var rows = table.Rows;
                        if (sortedBy >= 0)
                        {
                            bool numeric = table.Numeric(sortedBy);
                            double Number(string[] r) => sortedBy < r.Length && double.TryParse(new string(r[sortedBy].Where(c => char.IsDigit(c) || c is '.' or '-').ToArray()), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.MinValue;
                            string Word(string[] r) => sortedBy < r.Length ? r[sortedBy] : "";
                            rows = numeric ? (descending ? rows.OrderByDescending(Number) : rows.OrderBy(Number)).ToArray() : (descending ? rows.OrderByDescending(Word, StringComparer.CurrentCultureIgnoreCase) : rows.OrderBy(Word, StringComparer.CurrentCultureIgnoreCase)).ToArray();
                        }
                        host.Content = Pad(Rows(table with { Rows = rows }, column => { descending = sortedBy == column && !descending; sortedBy = column; Draw(); }, sortedBy, descending));
                    }
                    Right(Quiet("Copy", () => ChatCopy(table.Markdown())));
                    Right(Quiet("Copy as CSV", () => ChatCopy(table.Csv())));
                    Draw();
                    break;
                }
                case "diagram":
                {
                    FrameworkElement view;
                    try { view = DiagramView(Mermaid.Layout(Mermaid.Parse(content)), Undrawn); }
                    catch (NotSupportedException) { host.Content = Pad(Stack(CodeBody(content, "mermaid"), BlockNote(Mermaid.Unsupported))); break; }
                    var source = CodeBody(content, "mermaid");
                    Right(Segments(["Diagram", "Source"], 0, at => host.Content = Pad(at == 0 ? view : source)).View);
                    Right(Quiet("Copy image", () => _ = CopyImage(view)));
                    host.Content = Pad(view);
                    break;
                }
                case "html":
                {
                    var page = HtmlView(content, token);
                    var source = Pad(CodeBody(content, "html"));
                    Right(Segments(["Page", "Source"], 0, at => host.Content = at == 0 ? page : source).View);
                    host.Content = page;
                    break;
                }
                default:
                    host.Content = Pad(CodeMarkdown(content));
                    break;
            }
        }
        catch (Exception) { Undrawn(); }
        // A very long table shows its first rows; Copy has them all.
        FrameworkElement Rows(RichTable all, Action<int>? sort = null, int sortedBy = -1, bool descending = false)
        {
            int shown = RichLimits.Rows(all, int.MaxValue, RichLimits.PreviewCells);
            var view = TableView(all, shown, sort, sortedBy, descending, Undrawn);
            return shown == all.Rows.Length ? view : Stack(view, new TextBlock { Text = $"Showing {shown} of {all.Rows.Length}", FontSize = 12, Style = Token("MasonBodySecondary"), Margin = new Thickness(12, 8, 12, 0) });
        }
        void Undrawn() => host.Content = Pad(UndrawnBody(content, kind switch { "chart" => "json", "diagram" => "mermaid", "table" => "markdown", _ => kind }));
        var grid = new Grid();
        grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(header); Grid.SetRow(host, 1); grid.Children.Add(host);
        return grid;
    }

    /// <summary>HTML from a reply in a web view of its own: scripts run, but nothing loads from the network and no link leaves it.</summary>
    FrameworkElement HtmlView(string html, CancellationToken token)
    {
        var view = new WebView2 { HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, MinHeight = 240 };
        AutomationProperties.SetName(view, "Page from the reply");
        var problem = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, Style = Token("MasonBodySecondary"), Margin = new Thickness(16), Visibility = Visibility.Collapsed };
        var place = new Grid { Children = { view, problem } };
        bool started = false;
        place.Loaded += async (_, _) =>
        {
            if (started || token.IsCancellationRequested) return; started = true;
            view.Visibility = Visibility.Visible; problem.Visibility = Visibility.Collapsed;
            try
            {
                var env = await LocalBrowser("reply-webview");
                if (token.IsCancellationRequested) return;
                await view.EnsureCoreWebView2Async(env);
                var core = view.CoreWebView2; if (core == null || token.IsCancellationRequested) return;
                core.Settings.IsWebMessageEnabled = false; core.Settings.AreHostObjectsAllowed = false; core.Settings.IsPasswordAutosaveEnabled = false; core.Settings.IsGeneralAutofillEnabled = false;
                core.NewWindowRequested += (_, a) => a.Handled = true;
                core.PermissionRequested += (_, a) => a.State = CoreWebView2PermissionState.Deny;
                core.DownloadStarting += (_, a) => a.Cancel = true;
                core.LaunchingExternalUriScheme += (_, a) => a.Cancel = true;
                bool first = true;
                core.NavigationStarting += (_, a) => { if (first) { first = false; return; } a.Cancel = true; };
                core.FrameNavigationStarting += (_, a) => a.Cancel = true;
                core.NavigateToString(ChatContent.IsolatedHtml(html, root.ActualTheme == ElementTheme.Dark, scripts: true));
            }
            catch (Exception) when (token.IsCancellationRequested) { }
            // The next time it is shown it tries again, so nothing else has to be restarted.
            catch (Exception e)
            {
                started = false; view.Visibility = Visibility.Collapsed; problem.Visibility = Visibility.Visible;
                problem.Text = e.HResult == unchecked((int)0x80070002) ? "Install or repair the Microsoft Edge WebView2 Runtime, then open this page again." : "This page could not be shown. Source shows what is in it.";
            }
        };
        place.Unloaded += (_, _) => { if (token.IsCancellationRequested) view.Close(); };
        return place;
    }

    /// <summary>The Preview picker: "FROM THIS CONVERSATION", then "THE PROJECT", each row a title and its kind.</summary>
    static FrameworkElement PreviewPicker(IReadOnlyList<PreviewItem> conversation, IReadOnlyList<string> project, string? selected, Action<string> choose)
    {
        var panel = new StackPanel { Spacing = 2, Padding = new Thickness(6), MinWidth = 260 };
        void Section(string title) => panel.Children.Add(new TextBlock { Text = title, FontSize = 11, CharacterSpacing = 60, Style = Token("MasonCaptionTertiary"), Margin = new Thickness(8, panel.Children.Count == 0 ? 2 : 10, 8, 4) });
        void Item(string key, string title, string kind)
        {
            var row = new Grid { ColumnSpacing = 12 };
            row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
            row.Children.Add(new TextBlock { Text = title, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis });
            var tag = new TextBlock { Text = kind, FontSize = 12, Style = Token("MasonCaptionTertiary") }; Grid.SetColumn(tag, 1); row.Children.Add(tag);
            var button = new Button { Content = row, Style = Token(key == selected ? "MasonQuietFilled" : "MasonQuietButton"), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(8, 5, 8, 5) };
            AutomationProperties.SetName(button, title + ", " + kind);
            button.Click += (_, _) => choose(key);
            panel.Children.Add(button);
        }
        if (conversation.Count > 0) { Section("FROM THIS CONVERSATION"); foreach (var item in conversation) Item(item.Key, item.Title, item.KindLabel); }
        if (project.Count > 0) { Section("THE PROJECT"); foreach (var page in project) Item("site:" + page, page, "page"); }
        if (panel.Children.Count == 0) panel.Children.Add(new TextBlock { Text = "Tables, charts, diagrams and pages from replies show here.", FontSize = 13, TextWrapping = TextWrapping.Wrap, MaxWidth = 260, Margin = new Thickness(8) });
        return panel;
    }

    /// <summary>The Code panel's Preview tab: a picker over this session's replies and the project's pages.</summary>
    void BuildVisualPreview(CodeViewerEntry entry, ContentControl host, CodeSession session, CodeTab model, Action save, Action<string, string> open, CodeWorkspace scope)
    {
        string drawn = "";
        CodeViewerEntry? page = null;
        string[] ProjectPages()
        {
            try
            {
                var rootFolder = System.IO.Path.GetFullPath(session.Workspace);
                return System.IO.Directory.EnumerateFiles(rootFolder, "*.htm*", new System.IO.EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true })
                    .Select(f => System.IO.Path.GetRelativePath(rootFolder, f).Replace('\\', '/'))
                    .Where(f => !f.Split('/').Any(p => p is "node_modules" or "bin" or "obj" or ".git" or ".mason"))
                    .OrderBy(f => f.Count(c => c == '/')).ThenBy(f => f, StringComparer.OrdinalIgnoreCase).Take(20).ToArray();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return []; }
        }
        entry.ReleaseBrowser = () => page?.Dispose();
        entry.Refresh = () =>
        {
            var items = PreviewItems(session.Turns.Where(t => t.Role == "assistant").Select(t => t.Text));
            var pages = ProjectPages();
            var selected = model.Location is { Length: > 0 } wanted && (items.Any(i => i.Key == wanted) || wanted.StartsWith("site:", StringComparison.Ordinal)) ? wanted : items.LastOrDefault()?.Key ?? (pages.Length > 0 ? "site:" + pages[0] : null);
            string signature = selected + "|" + string.Join(',', items.Select(i => i.Key)) + "|" + root.ActualTheme;
            if (signature == drawn && host.Content != null) return;
            drawn = signature;
            page?.Dispose(); page = null;
            var picker = new Button { Style = Token("MasonQuietButton"), Height = 30, Padding = new Thickness(10, 0, 10, 0) };
            var current = items.FirstOrDefault(i => i.Key == selected);
            string label = current?.Title ?? (selected?.StartsWith("site:", StringComparison.Ordinal) == true ? selected[5..] : "Nothing to preview yet");
            picker.Content = Row(new TextBlock { Text = label, FontSize = 13, MaxWidth = 280, TextTrimming = TextTrimming.CharacterEllipsis }, new FontIcon { Glyph = "", FontSize = 10 });
            AutomationProperties.SetName(picker, "Choose what to preview");
            var flyout = new Flyout();
            flyout.Content = PreviewPicker(items, pages, selected, key => { flyout.Hide(); model.Location = key; save(); drawn = ""; entry.Refresh?.Invoke(); });
            picker.Flyout = flyout;
            FrameworkElement body;
            // The reply block this tab draws; Code marks it "Showing in Preview" only while this tab is the one in view.
            entry.ShowingKey = current?.Key;
            if (current != null) body = VisualPreview(current.Kind, current.Title, current.Content, entry.Cancellation.Token);
            else if (selected?.StartsWith("site:", StringComparison.Ordinal) == true)
            {
                var pageHost = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
                page = new CodeViewerEntry { Tab = new TabViewItem() };
                try { BuildCodeBrowser(page, pageHost, new CodeTab { Kind = "site", Target = selected[5..] }, scope, save, open, session, null, bare: true); }
                catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { pageHost.Content = CodeNote(e.Message); }
                body = pageHost;
            }
            else body = new Border { Padding = new Thickness(20), Child = new TextBlock { Text = "Tables, charts, diagrams and pages from replies show here. Open one from a reply, or pick a project page.", TextWrapping = TextWrapping.Wrap, Style = Token("MasonBodySecondary") } };
            var top = new Border { Padding = new Thickness(10, 8, 10, 0), Child = picker };
            var grid = new Grid();
            grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
            grid.Children.Add(top); Grid.SetRow(body, 1); grid.Children.Add(body);
            host.Content = grid;
            SyncPreviewMark();
        };
        entry.Refresh();
    }
}

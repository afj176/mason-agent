using System.Text;
using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;

namespace Mason;

/// <summary>
/// Rich replies (docs/design/rich-replies.md): every block of a reply sits in a card with a 34 px header, its label on
/// the left and quiet text buttons on the right. Tables are real tables, ```chart blocks are drawn charts, ```mermaid
/// flowcharts and sequence diagrams are drawn natively, code carries its file and lines and colours by language, and
/// pictures show inline. Open sends a block to the side panel's Preview; the block then says "Showing in Preview".
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>The code workspace's project and file opener, for code blocks that name a project file.</summary>
    Func<string?>? replyWorkspace;
    Action<string, int?>? openReplyFile;

    readonly List<(string Key, WeakReference<FrameworkElement> Mark)> previewMarks = [];
    string? previewShowing;
    static string BlockKey(string kind, string content) => kind + ":" + CodeProtocol.Hash(Encoding.UTF8.GetBytes(content))[..12];

    /// <summary>Marks the block now open in Preview (and unmarks the one before).</summary>
    void ShowingInPreview(string? key)
    {
        previewShowing = key;
        previewMarks.RemoveAll(m => !m.Mark.TryGetTarget(out _));
        foreach (var (markKey, weak) in previewMarks) if (weak.TryGetTarget(out var mark)) mark.Visibility = markKey == key ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>What Chat's and Code's Preview panels show right now (null when closed or showing something else).</summary>
    Func<string?>? chatPreviewShowing, codePreviewShowing;

    /// <summary>Marks only the block the visible page's Preview panel is actually showing; none when it is closed.</summary>
    void SyncPreviewMark() => ShowingInPreview(currentRoute switch { "Chat" => chatPreviewShowing?.Invoke(), "Code" => codePreviewShowing?.Invoke(), _ => null });

    FrameworkElement PreviewMark(string key)
    {
        var mark = new TextBlock { Text = "Showing in Preview", FontSize = 12, Style = Token("MasonAccentText"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0), Visibility = key == previewShowing ? Visibility.Visible : Visibility.Collapsed };
        previewMarks.Add((key, new WeakReference<FrameworkElement>(mark)));
        return mark;
    }

    /// <summary>A reply block: a card with a 34 px header (label, then quiet text buttons) over its body.</summary>
    static Border BlockCard(string label, FrameworkElement body, FrameworkElement? mark, params (string Label, Action<bool> Act)[] actions)
    {
        var header = new Grid { Style = Token("MasonBlockHeader"), ColumnSpacing = 2 };
        header.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        var name = new TextBlock { Text = label, FontSize = 12, Style = Token("MasonBodySecondary"), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis };
        header.Children.Add(name);
        int column = 1;
        if (mark != null) { header.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); Grid.SetColumn(mark, column++); header.Children.Add(mark); }
        foreach (var (text, act) in actions)
        {
            var button = new Button { Content = text, Style = Token("MasonQuietButton"), Height = 26, FontSize = 12, Padding = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            button.Click += (_, _) => act(Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down));
            AutomationProperties.SetName(button, text + " · " + label);
            header.ColumnDefinitions.Add(new() { Width = GridLength.Auto }); Grid.SetColumn(button, column++); header.Children.Add(button);
        }
        var stack = new StackPanel();
        stack.Children.Add(header); stack.Children.Add(body);
        var card = new Border { Child = stack, Style = Token("MasonBlockCard") };
        AutomationProperties.SetName(card, label);
        return card;
    }

    static void SetHeaderButton(Border card, string from, string to)
    {
        if (card.Child is StackPanel { Children: [Grid header, ..] })
            foreach (var button in header.Children.OfType<Button>()) if (button.Content as string == from) { button.Content = to; AutomationProperties.SetName(button, to); }
    }

    static void SetHeaderLabel(Border card, string label)
    {
        if (card.Child is StackPanel { Children: [Grid header, ..] } && header.Children.FirstOrDefault() is TextBlock name) name.Text = label;
    }

    static void SetBody(Border card, FrameworkElement body)
    {
        if (card.Child is StackPanel stack && stack.Children.Count > 1) stack.Children[1] = body;
    }

    // ---- code ------------------------------------------------------------------------------------------------------

    /// <summary>Code coloured by language: keywords, functions, numbers, strings and comments, in the board's colours.</summary>
    static RichTextBlock CodeColoured(string code, string language, double size = 13)
    {
        var text = new RichTextBlock { FontFamily = new FontFamily("Cascadia Code, Consolas"), FontSize = size, LineHeight = size * 1.55, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.NoWrap };
        var paragraph = new Paragraph(); text.Blocks.Add(paragraph);
        var runs = new List<(Run Run, RichTokenKind Kind)>();
        var lines = code.Replace("\r\n", "\n").Split('\n');
        // Each coloured word is an element of its own: thousands of lines of them would hold up the window for seconds.
        bool coloured = lines.Length <= RichLimits.CodeLines && code.Length <= RichLimits.CodeCharacters;
        for (int i = 0; i < lines.Length; i++)
        {
            foreach (var token in coloured ? RichCode.Tokens(lines[i], language) : [new(RichTokenKind.Plain, lines[i])])
            {
                var run = new Run { Text = token.Text }; paragraph.Inlines.Add(run);
                if (token.Kind != RichTokenKind.Plain) runs.Add((run, token.Kind));
            }
            if (i < lines.Length - 1) paragraph.Inlines.Add(new LineBreak());
        }
        void Theme()
        {
            bool contrast = new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast, dark = text.ActualTheme == ElementTheme.Dark;
            foreach (var (run, kind) in runs)
            {
                if (contrast) { run.ClearValue(TextElement.ForegroundProperty); continue; }
                string hex = kind switch
                {
                    RichTokenKind.Keyword => dark ? "C59BE0" : "8A4FB0",
                    RichTokenKind.Function => dark ? "8FB4E8" : "2E5E9E",
                    RichTokenKind.Number => dark ? "E8A07F" : "A3401F",
                    RichTokenKind.String => dark ? "8CCB9B" : "2F7A45",
                    _ => dark ? "9C958B" : "8A837A"
                };
                run.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, Convert.ToByte(hex[..2], 16), Convert.ToByte(hex[2..4], 16), Convert.ToByte(hex[4..], 16)));
                if (kind == RichTokenKind.Comment) run.FontStyle = Windows.UI.Text.FontStyle.Italic;
            }
        }
        text.Loaded += (_, _) => Theme(); text.ActualThemeChanged += (_, _) => Theme();
        return text;
    }

    static FrameworkElement CodeBody(string code, string language)
    {
        var text = CodeColoured(code, language, 13); text.Margin = new Thickness(12, 10, 12, 10);
        return new ScrollViewer { Content = text, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollMode = ScrollMode.Disabled };
    }

    /// <summary>A code block: its file and lines (or the language), Copy, and Open file when it names a project file.</summary>
    FrameworkElement CodeBlock(ChatBlock block, Action<ChatArtifact>? preview, string? workspace, Action<string, int?>? openFile)
    {
        var fence = RichFence.Parse(block.Info.Length > 0 ? block.Info : block.Language, block.Before);
        var actions = new List<(string, Action<bool>)> { ("Copy", _ => ChatCopy(block.Text)) };
        string? projectFile = null;
        if (fence.Path != null && workspace != null)
            try { var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(workspace, fence.Path)); if (full.StartsWith(System.IO.Path.GetFullPath(workspace), StringComparison.OrdinalIgnoreCase) && System.IO.File.Exists(full)) projectFile = fence.Path; }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or System.IO.PathTooLongException) { }
        if (projectFile != null && openFile != null) actions.Add(("Open file", _ => openFile(projectFile, fence.From)));
        else if (fence.Language == "html" && preview != null) actions.Add(("Open", _ => { ShowingInPreview(BlockKey("html", block.Text)); preview(new("Page", "html", block.Text)); }));
        var body = new StackPanel();
        body.Children.Add(CodeBody(block.Text, fence.Language));
        var mark = fence.Language == "html" ? PreviewMark(BlockKey("html", block.Text)) : null;
        return BlockCard(fence.Label, body, mark, actions.ToArray());
    }

    // ---- tables ----------------------------------------------------------------------------------------------------

    /// <summary>A real table: header row, row lines, numbers right-aligned in tabular figures, up to <paramref name="max"/> rows.</summary>
    static FrameworkElement TableView(RichTable table, int max, Action<int>? sort = null, int sortedBy = -1, bool descending = false, Action? failed = null)
    {
        // Cells wrap (never "…") and show their bold, italic, code and links; TablePanel shares the card's width.
        int columns = table.Header.Length;
        var numeric = Enumerable.Range(0, columns).Select(table.Numeric).ToArray();
        var panel = new TablePanel(numeric, failed);
        var rows = table.Rows.Take(max).ToArray();
        for (int r = 0; r <= rows.Length; r++)
        {
            var line = new Border { BorderThickness = new Thickness(0, r == 0 ? 0 : 1, 0, 0), BorderBrush = Hex("8A837A", 64) };
            if (r == 0) line.Background = Hex("8A837A", 20);
            var cells = new FrameworkElement[columns];
            for (int c = 0; c < columns; c++)
            {
                string value = r == 0 ? table.Header[c] : c < rows[r - 1].Length ? rows[r - 1][c] : "";
                var text = ChatInline(value, r == 0 ? 12.5 : 13);
                text.LineHeight = (r == 0 ? 12.5 : 13) * 1.45; text.Padding = new Thickness(12, 7, 12, 7); text.IsTextSelectionEnabled = r > 0;
                text.TextAlignment = numeric[c] ? TextAlignment.Right : TextAlignment.Left;
                if (numeric[c]) text.TextWrapping = TextWrapping.NoWrap;
                FrameworkElement cell = text;
                if (r == 0)
                {
                    text.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                    if (sort != null)
                    {
                        if (c == sortedBy && text.Blocks.FirstOrDefault() is Paragraph paragraph) paragraph.Inlines.Add(new Run { Text = descending ? " ↓" : " ↑" });
                        var column = c; var button = new Button { Content = text, Style = Token("MasonQuietButton"), Padding = new Thickness(0), CornerRadius = new CornerRadius(0), HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch, HorizontalContentAlignment = numeric[c] ? HorizontalAlignment.Right : HorizontalAlignment.Left, VerticalContentAlignment = VerticalAlignment.Top };
                        button.Click += (_, _) => sort(column); AutomationProperties.SetName(button, "Sort by " + RichInline.Plain(value));
                        cell = button;
                    }
                }
                cells[c] = cell;
            }
            panel.AddRow(line, cells);
        }
        var scroller = new ScrollViewer { Content = panel, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollMode = ScrollMode.Disabled };
        // The scroller offers endless width, so the panel is told the width the card really has.
        scroller.SizeChanged += (_, e) => { if (Math.Abs(panel.Viewport - e.NewSize.Width) > .5) { panel.Viewport = e.NewSize.Width; panel.InvalidateMeasure(); } };
        return scroller;
    }

    /// <summary>
    /// Lays a reply table out (RichTableLayout): numbers keep their natural width, right-aligned and unwrapped; text
    /// columns that fit keep theirs and the long ones share the rest of the card and wrap, so a two-column text table
    /// fills the card. When even the narrowest text columns do not fit, the table scrolls sideways.
    /// </summary>
    sealed class TablePanel(bool[] numeric, Action? failed) : Panel
    {
        readonly List<(Border Line, FrameworkElement[] Cells)> rows = [];
        double[] widths = [], heights = [];
        public double Viewport = double.PositiveInfinity;
        public void AddRow(Border line, FrameworkElement[] cells) { rows.Add((line, cells)); Children.Add(line); foreach (var cell in cells) Children.Add(cell); }

        // The window asks for these sizes in the middle of its layout, where an error can't be caught any more.
        bool broken;
        Windows.Foundation.Size Guarded(Func<Windows.Foundation.Size> layout)
        {
            if (!broken) try { return layout(); } catch (Exception) { broken = true; AfterDrawing(this, failed); }
            return new(0, 0);
        }
        protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size available) => Guarded(() => Sized(available));
        protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size final) => Guarded(() => Placed(final));

        Windows.Foundation.Size Sized(Windows.Foundation.Size available)
        {
            var natural = new double[numeric.Length];
            var endless = new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity);
            foreach (var (_, cells) in rows)
                for (int c = 0; c < cells.Length; c++) { cells[c].Measure(endless); natural[c] = Math.Max(natural[c], cells[c].DesiredSize.Width); }
            widths = RichTableLayout.Widths(natural, numeric, double.IsFinite(available.Width) ? available.Width : Viewport);
            heights = new double[rows.Count];
            for (int r = 0; r < rows.Count; r++)
                for (int c = 0; c < rows[r].Cells.Length; c++) { rows[r].Cells[c].Measure(new(widths[c], double.PositiveInfinity)); heights[r] = Math.Max(heights[r], rows[r].Cells[c].DesiredSize.Height); }
            for (int r = 0; r < rows.Count; r++) rows[r].Line.Measure(new(widths.Sum(), heights[r]));
            return new(widths.Sum(), heights.Sum() + 2);
        }

        Windows.Foundation.Size Placed(Windows.Foundation.Size final)
        {
            double y = 0, total = widths.Sum();
            for (int r = 0; r < rows.Count && r < heights.Length; r++)
            {
                rows[r].Line.Arrange(new(0, y, total, heights[r]));
                double x = 0;
                for (int c = 0; c < rows[r].Cells.Length && c < widths.Length; c++) { rows[r].Cells[c].Arrange(new(x, y, widths[c], heights[r])); x += widths[c]; }
                y += heights[r];
            }
            return final;
        }
    }

    FrameworkElement TableBlock(ChatBlock block, Action<ChatArtifact>? preview)
    {
        string markdown = block.Text; RichTable table;
        try { table = RichTables.Parse(markdown); }
        catch (FormatException) { return UndrawnBlock(block); }
        int max = RichLimits.Rows(table, 200, RichLimits.Cells);
        string key = BlockKey("table", markdown);
        Border card = null!;
        var body = new StackPanel();
        var view = TableView(table, max, failed: () => Undraw(card, block));
        body.Children.Add(view);
        if (table.Rows.Length > max)
        {
            var more = new Grid { Style = Token("MasonStepFooter") };
            more.Children.Add(new TextBlock { Text = $"Showing {max} of {table.Rows.Length}", FontSize = 12, Style = Token("MasonBodySecondary"), VerticalAlignment = VerticalAlignment.Center });
            if (preview != null) { var open = CodeLink("Open", (_, _) => { ShowingInPreview(key); preview(new("Table", "table", markdown)); }); open.FontSize = 12; open.HorizontalAlignment = HorizontalAlignment.Right; more.Children.Add(open); }
            body.Children.Add(more);
        }
        string label = "Table · " + table.Rows.Length + (table.Rows.Length == 1 ? " row" : " rows");
        bool charted = false;
        var actions = new List<(string, Action<bool>)>
        {
            ("Copy", shift => ChatCopy(shift ? table.Csv() : table.Markdown())),
        };
        if (RichTables.TryChart(table) is { } chart)
            actions.Add(("Chart it", _ => Charted(!charted)));
        void Charted(bool on)
        {
            charted = on;
            if (charted) { SetBody(card, ChartCanvas(chart, 170, failed: () => Charted(false))); SetHeaderLabel(card, chart.Title); SetHeaderButton(card, "Chart it", "Show table"); }
            else { SetBody(card, body); SetHeaderLabel(card, label); SetHeaderButton(card, "Show table", "Chart it"); }
        }
        if (preview != null) actions.Add(("Open", _ => { ShowingInPreview(key); preview(new("Table", "table", markdown)); }));
        card = BlockCard(label, body, preview != null ? PreviewMark(key) : null, actions.ToArray());
        return card;
    }

    // ---- charts ----------------------------------------------------------------------------------------------------

    static readonly string[] SeriesColours = ["C9683F", "5E5850", "2E5E9E", "2F7A45", "8A4FB0", "B8892B"];
    static SolidColorBrush Hex(string hex, byte alpha = 255) => new(Windows.UI.Color.FromArgb(alpha, Convert.ToByte(hex[..2], 16), Convert.ToByte(hex[2..4], 16), Convert.ToByte(hex[4..], 16)));

    /// <summary>A chart drawn natively, about <paramref name="height"/> px tall, redrawn when its width changes.</summary>
    static FrameworkElement ChartCanvas(RichChart chart, double height, string? kind = null, Action? failed = null)
    {
        kind ??= chart.Kind;
        var canvas = new Canvas { Height = height, HorizontalAlignment = HorizontalAlignment.Stretch, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        AutomationProperties.SetName(canvas, Describe(chart, kind));
        double drawnWidth = -1;
        void Draw(double width)
        {
            if (width < 40 || Math.Abs(width - drawnWidth) < 1) return;
            drawnWidth = width; canvas.Children.Clear();
            bool dark = canvas.ActualTheme == ElementTheme.Dark; var muted = Hex(dark ? "9C958B" : "7A736A"); var rule = Hex(dark ? "3A3631" : "E4DED5");
            TextBlock Label(string text, double x, double y, TextAlignment align = TextAlignment.Left, double size = 10)
            {
                var t = new TextBlock { Text = text, FontSize = size, Foreground = muted, Width = 60, TextAlignment = align };
                Canvas.SetLeft(t, align == TextAlignment.Center ? x - 30 : align == TextAlignment.Right ? x - 60 : x); Canvas.SetTop(t, y);
                canvas.Children.Add(t); return t;
            }
            if (kind == "number")
            {
                var value = chart.Series.FirstOrDefault()?.Values.LastOrDefault() ?? 0;
                var big = new TextBlock { Text = RichCharts.Label(value, chart.Unit), FontSize = 40, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
                Canvas.SetLeft(big, 20); Canvas.SetTop(big, height / 2 - 34); canvas.Children.Add(big);
                if (chart.X.Length > 0) Label(chart.X[^1], 22, height / 2 + 18, size: 12);
                return;
            }
            if (kind == "donut")
            {
                var values = chart.Series[0].Values; double total = values.Sum(v => Math.Max(0, v)); if (total <= 0) return;
                double r = height / 2 - 12, cx = 20 + r, cy = height / 2, angle = -Math.PI / 2;
                for (int i = 0; i < values.Length; i++)
                {
                    double sweep = Math.Max(0, values[i]) / total * Math.PI * 2; if (sweep <= 0) continue;
                    if (sweep >= Math.PI * 2 - 1e-6) sweep = Math.PI * 2 - 1e-3;
                    var start = new Windows.Foundation.Point(cx + r * Math.Cos(angle), cy + r * Math.Sin(angle));
                    var end = new Windows.Foundation.Point(cx + r * Math.Cos(angle + sweep), cy + r * Math.Sin(angle + sweep));
                    var figure = new PathFigure { StartPoint = start, IsClosed = false };
                    figure.Segments.Add(new ArcSegment { Point = end, Size = new Windows.Foundation.Size(r, r), IsLargeArc = sweep > Math.PI, SweepDirection = SweepDirection.Clockwise });
                    var geometry = new PathGeometry(); geometry.Figures.Add(figure);
                    canvas.Children.Add(new Microsoft.UI.Xaml.Shapes.Path { Data = geometry, Stroke = Hex(SeriesColours[i % SeriesColours.Length]), StrokeThickness = 18 });
                    var swatch = new Rectangle { Width = 9, Height = 9, RadiusX = 2, RadiusY = 2, Fill = Hex(SeriesColours[i % SeriesColours.Length]) };
                    double ly = 14 + i * 18; Canvas.SetLeft(swatch, cx + r + 34); Canvas.SetTop(swatch, ly + 3); canvas.Children.Add(swatch);
                    var name = new TextBlock { Text = (i < chart.X.Length ? chart.X[i] : "") + "  " + RichCharts.Label(values[i], chart.Unit), FontSize = 11.5 };
                    Canvas.SetLeft(name, cx + r + 50); Canvas.SetTop(name, ly - 1); canvas.Children.Add(name);
                    angle += sweep;
                }
                return;
            }
            double max = chart.Series.SelectMany(s => s.Values).DefaultIfEmpty(0).Max();
            var ticks = RichCharts.Ticks(max);
            double top = Math.Max(ticks.LastOrDefault(), max); if (top <= 0) top = 1;
            double left = 44, right = width - 14, plotTop = 20, bottom = height - 25;
            double Y(double v) => bottom - Math.Max(0, v) / top * (bottom - plotTop);
            foreach (var tick in ticks)
            {
                double y = Y(tick);
                canvas.Children.Add(new Line { X1 = left, X2 = right, Y1 = y, Y2 = y, Stroke = rule, StrokeThickness = 1 });
                if (tick > 0) Label(RichCharts.Label(tick, chart.Unit), 6, y - 7);
            }
            int n = Math.Max(1, chart.X.Length > 0 ? chart.X.Length : chart.Series.Max(s => s.Values.Length));
            double slot = (right - left) / n;
            int every = Math.Max(1, (int)Math.Ceiling(n * 40 / (right - left)));
            for (int i = 0; i < n; i += every) if (i < chart.X.Length) Label(chart.X[i], left + slot * (i + .5), bottom + 6, TextAlignment.Center);
            int s = chart.Series.Length;
            for (int j = 0; j < s; j++)
            {
                var brush = Hex(SeriesColours[j % SeriesColours.Length]); var values = chart.Series[j].Values;
                if (kind == "bar")
                {
                    double barWidth = Math.Min(44, slot * .66 / s);
                    for (int i = 0; i < Math.Min(n, values.Length); i++)
                    {
                        double x = left + slot * i + (slot - barWidth * s) / 2 + j * barWidth, y = Y(values[i]);
                        var bar = new Rectangle { Width = Math.Max(1, barWidth - (s > 1 ? 2 : 0)), Height = Math.Max(0, bottom - y), RadiusX = 3, RadiusY = 3, Fill = brush };
                        Canvas.SetLeft(bar, x); Canvas.SetTop(bar, y); canvas.Children.Add(bar);
                    }
                }
                else
                {
                    var points = new PointCollection();
                    for (int i = 0; i < Math.Min(n, values.Length); i++) points.Add(new Windows.Foundation.Point(left + slot * (i + .5), Y(values[i])));
                    if (kind == "area" && points.Count > 1)
                    {
                        var area = new PointCollection(); foreach (var p in points) area.Add(p);
                        area.Add(new Windows.Foundation.Point(points[^1].X, bottom)); area.Add(new Windows.Foundation.Point(points[0].X, bottom));
                        canvas.Children.Add(new Polygon { Points = area, Fill = Hex(SeriesColours[j % SeriesColours.Length], 46) });
                    }
                    canvas.Children.Add(new Polyline { Points = points, Stroke = brush, StrokeThickness = 2, StrokeLineJoin = PenLineJoin.Round });
                    foreach (var p in points) { var dot = new Ellipse { Width = 6, Height = 6, Fill = brush }; Canvas.SetLeft(dot, p.X - 3); Canvas.SetTop(dot, p.Y - 3); canvas.Children.Add(dot); }
                }
            }
            if (s > 1)
            {
                double x = left;
                for (int j = 0; j < s; j++)
                {
                    var swatch = new Rectangle { Width = 9, Height = 9, RadiusX = 2, RadiusY = 2, Fill = Hex(SeriesColours[j % SeriesColours.Length]) };
                    Canvas.SetLeft(swatch, x); Canvas.SetTop(swatch, 4); canvas.Children.Add(swatch);
                    var name = new TextBlock { Text = chart.Series[j].Name, FontSize = 10.5, Foreground = muted }; Canvas.SetLeft(name, x + 13); Canvas.SetTop(name, 1); canvas.Children.Add(name);
                    x += 26 + chart.Series[j].Name.Length * 6;
                }
            }
        }
        canvas.SizeChanged += (_, e) => DrawLater(canvas, () => Draw(e.NewSize.Width), failed);
        canvas.ActualThemeChanged += (_, _) => DrawLater(canvas, () => { drawnWidth = -1; Draw(canvas.ActualWidth); }, failed);
        return new Border { Child = canvas, Padding = new Thickness(0, 4, 0, 4) };
    }

    static string Describe(RichChart chart, string kind)
    {
        var first = chart.Series.FirstOrDefault();
        string range = first is { Values.Length: > 0 } && chart.X.Length > 0 ? $", from {RichCharts.Label(first.Values[0], chart.Unit)} in {chart.X[0]} to {RichCharts.Label(first.Values[^1], chart.Unit)} in {chart.X[^1]}" : "";
        string name = kind switch { "line" => "Line chart", "area" => "Area chart", "donut" => "Donut chart", "number" => "Number", _ => "Bar chart" };
        return name + " of " + (chart.Title.Length > 0 ? chart.Title : first?.Name ?? "values") + range;
    }

    FrameworkElement ChartBlock(ChatBlock block, Action<ChatArtifact>? preview)
    {
        if (!RichCharts.TryParse(block.Text, out var chart, out _) || chart == null) return UndrawnBlock(block);
        string key = BlockKey("chart", block.Text);
        Border card = null!;
        var view = ChartCanvas(chart, 170, failed: () => Undraw(card, block));
        var actions = new List<(string, Action<bool>)>
        {
            ("Copy image", shift => { _ = CopyImage(view); }),
            ("Save", shift => { _ = SaveVisual(RichCharts.Slug(chart.Title.Length > 0 ? chart.Title : "chart"), () => RichCharts.Svg(chart), view); }),
        };
        if (preview != null) actions.Add(("Open", _ => { ShowingInPreview(key); preview(new(chart.Title.Length > 0 ? chart.Title : "Chart", "chart", block.Text)); }));
        card = BlockCard(chart.Title.Length > 0 ? chart.Title : "Chart", view, preview != null ? PreviewMark(key) : null, actions.ToArray());
        return card;
    }

    // ---- diagrams --------------------------------------------------------------------------------------------------

    /// <summary>A flowchart or sequence diagram drawn natively from its layout, scaled down to fit.</summary>
    static FrameworkElement DiagramView(DiagramLayout layout, Action? failed = null)
    {
        var host = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Left };
        bool? drawnDark = null;
        void Draw() { bool dark = host.ActualTheme == ElementTheme.Dark; if (drawnDark == dark && host.Content != null) return; drawnDark = dark; host.Content = DiagramDrawing(layout, dark); }
        host.Loaded += (_, _) => DrawLater(host, Draw, failed); host.ActualThemeChanged += (_, _) => DrawLater(host, Draw, failed);
        return new Border { Child = host, Padding = new Thickness(12, 10, 12, 10) };
    }

    /// <summary>The board's diagram colours: boxes #F6F4F0 on #DCD6CD, dark text, #8A837A lines (and their dark twins).</summary>
    static FrameworkElement DiagramDrawing(DiagramLayout layout, bool dark)
    {
        var canvas = new Canvas { Width = layout.Width, Height = layout.Height };
        var line = Hex(dark ? "9C958B" : "8A837A"); var stroke = Hex(dark ? "4A453F" : "DCD6CD"); var ink = Hex(dark ? "E8E4DE" : "1F1D1A");
        var fill = Hex(dark ? "2A2723" : "F6F4F0"); var mono = new FontFamily("Cascadia Mono, Consolas");
        foreach (var l in layout.Lifelines)
            canvas.Children.Add(new Line { X1 = l.Points[0], Y1 = l.Points[1], X2 = l.Points[2], Y2 = l.Points[3], Stroke = stroke, StrokeThickness = 1, StrokeDashArray = [4, 4] });
        foreach (var l in layout.Lines)
        {
            var points = new PointCollection();
            for (int i = 0; i + 1 < l.Points.Length; i += 2) points.Add(new Windows.Foundation.Point(l.Points[i], l.Points[i + 1]));
            var path = new Polyline { Points = points, Stroke = line, StrokeThickness = 1.4 };
            if (l.Dashed) path.StrokeDashArray = [4, 3];
            canvas.Children.Add(path);
            if (l.Arrow && points.Count >= 2)
            {
                var a = points[^2]; var b = points[^1]; double angle = Math.Atan2(b.Y - a.Y, b.X - a.X), size = 7;
                var head = new Polygon { Fill = line, Points = [b, new(b.X - size * Math.Cos(angle - .45), b.Y - size * Math.Sin(angle - .45)), new(b.X - size * Math.Cos(angle + .45), b.Y - size * Math.Sin(angle + .45))] };
                canvas.Children.Add(head);
            }
            if (l.Label.Length > 0)
            {
                var label = new Border { Background = Hex(dark ? "1F1D1A" : "FFFFFF"), Padding = new Thickness(3, 0, 3, 0), Child = new TextBlock { Text = l.Label, FontSize = 11, Foreground = line } };
                double w = Mermaid.TextWidth(l.Label, 11) + 6;
                Canvas.SetLeft(label, l.LabelX - w / 2); Canvas.SetTop(label, l.LabelY - 13); canvas.Children.Add(label);
            }
        }
        foreach (var b in layout.Boxes)
        {
            FrameworkElement shape = b.Shape == "diamond"
                ? new Polygon { Fill = fill, Stroke = stroke, StrokeThickness = 1, Points = [new(b.Width / 2, 0), new(b.Width, b.Height / 2), new(b.Width / 2, b.Height), new(0, b.Height / 2)] }
                : new Rectangle { Width = b.Width, Height = b.Height, Fill = fill, Stroke = stroke, StrokeThickness = 1, RadiusX = b.Shape is "round" or "circle" ? b.Height / 2 : 8, RadiusY = b.Shape is "round" or "circle" ? b.Height / 2 : 8 };
            var holder = new Grid { Width = b.Width, Height = b.Height };
            holder.Children.Add(shape);
            holder.Children.Add(new TextBlock { Text = b.Label, FontFamily = mono, FontSize = 12, Foreground = ink, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Center });
            AutomationProperties.SetName(holder, b.Label);
            Canvas.SetLeft(holder, b.X); Canvas.SetTop(holder, b.Y); canvas.Children.Add(holder);
        }
        var box = new Viewbox { Child = canvas, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly, HorizontalAlignment = HorizontalAlignment.Left, MaxHeight = Math.Max(120, layout.Height) };
        return box;
    }

    FrameworkElement DiagramBlock(ChatBlock block, Action<ChatArtifact>? preview)
    {
        DiagramLayout layout;
        try { layout = Mermaid.Layout(Mermaid.Parse(block.Text)); }
        catch (NotSupportedException) { return SourceDiagram(block, Mermaid.Unsupported); }
        catch (Exception) { return SourceDiagram(block, RichReplies.Undrawn); }
        string key = BlockKey("diagram", block.Text);
        Border card = null!; bool showing = false;
        var view = DiagramView(layout, () => Undraw(card, block));
        var source = CodeBody(block.Text, "mermaid");
        var actions = new List<(string, Action<bool>)>
        {
            ("Show source", _ => { showing = !showing; SetBody(card, showing ? source : view); SetHeaderButton(card, showing ? "Show source" : "Show diagram", showing ? "Show diagram" : "Show source"); }),
            ("Copy image", shift => { _ = CopyImage(view); }),
        };
        if (preview != null) actions.Add(("Open", _ => { ShowingInPreview(key); preview(new("Diagram", "diagram", block.Text)); }));
        card = BlockCard("Diagram", view, preview != null ? PreviewMark(key) : null, actions.ToArray());
        return card;
    }

    /// <summary>A diagram that is not drawn: its source, with Show source pressed, and why.</summary>
    FrameworkElement SourceDiagram(ChatBlock block, string why)
    {
        var body = new StackPanel();
        body.Children.Add(CodeBody(block.Text, "mermaid"));
        if (!arriving) body.Children.Add(BlockNote(why));
        var card = BlockCard("Diagram", body, null, ("Copy", _ => ChatCopy(block.Text)));
        if (card.Child is StackPanel { Children: [Grid header, ..] })
        {
            var pressed = new Microsoft.UI.Xaml.Controls.Primitives.ToggleButton { Content = "Show source", IsChecked = true, IsEnabled = false, Height = 26, FontSize = 12, Padding = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            header.ColumnDefinitions.Insert(1, new() { Width = GridLength.Auto });
            foreach (var child in header.Children.OfType<FrameworkElement>().Where(c => Grid.GetColumn(c) >= 1)) Grid.SetColumn(child, Grid.GetColumn(child) + 1);
            Grid.SetColumn(pressed, 1); header.Children.Add(pressed);
        }
        return card;
    }

    // ---- pictures --------------------------------------------------------------------------------------------------

    static readonly System.Text.RegularExpressions.Regex PictureLine = new(@"^!\[(?<alt>[^\]]*)\]\((?<src>[^)\s]+)[^)]*\)$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>A picture the reply points at: a project file (never the network), up to 480 px wide, with Open.</summary>
    FrameworkElement? PictureBlock(ChatBlock block, string? workspace, Action<string, int?>? openFile)
    {
        var match = PictureLine.Match(block.Text.Trim());
        if (!match.Success || workspace == null) return null;
        string src = Uri.UnescapeDataString(match.Groups["src"].Value);
        if (src.Contains("://")) return null;
        string full;
        try { full = System.IO.Path.GetFullPath(System.IO.Path.Combine(workspace, src)); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException) { return null; }
        if (!full.StartsWith(System.IO.Path.GetFullPath(workspace), StringComparison.OrdinalIgnoreCase) || !System.IO.File.Exists(full)) return null;
        var image = new Image { Source = new BitmapImage(new Uri(full)), MaxWidth = 480, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(12, 10, 12, 10) };
        string alt = match.Groups["alt"].Value;
        AutomationProperties.SetName(image, alt.Length > 0 ? alt : System.IO.Path.GetFileName(full));
        var actions = openFile != null ? new (string, Action<bool>)[] { ("Open", _ => openFile(src, null)) } : [];
        var card = BlockCard(alt.Length > 0 ? alt : System.IO.Path.GetFileName(src), image, null, actions);
        image.ImageFailed += (_, _) => AfterDrawing(image, () => SetBody(card, UndrawnBody(block.Text, "markdown")));
        return card;
    }

    // ---- copy and save ---------------------------------------------------------------------------------------------

    async Task CopyImage(FrameworkElement element)
    {
        try
        {
            var stream = await RenderPng(element);
            var data = new DataPackage(); data.SetBitmap(Windows.Storage.Streams.RandomAccessStreamReference.CreateFromStream(stream));
            await Copied.Put(data);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.Runtime.InteropServices.COMException) { Copied.Refused("The picture could not be copied."); }
    }

    static async Task<Windows.Storage.Streams.InMemoryRandomAccessStream> RenderPng(FrameworkElement element)
    {
        var bitmap = new RenderTargetBitmap();
        await bitmap.RenderAsync(element);
        var pixels = await bitmap.GetPixelsAsync();
        var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
        var dpi = element.XamlRoot?.RasterizationScale ?? 1;
        encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied, (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96 * dpi, 96 * dpi, System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(pixels));
        await encoder.FlushAsync();
        stream.Seek(0);
        return stream;
    }

    /// <summary>Save as PNG (as drawn) or SVG (from the block's own data).</summary>
    async Task SaveVisual(string name, Func<string> svg, FrameworkElement element)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = name.Length > 0 ? name : "picture" };
            picker.FileTypeChoices.Add("PNG picture", new List<string> { ".png" });
            picker.FileTypeChoices.Add("SVG drawing", new List<string> { ".svg" });
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            var file = await picker.PickSaveFileAsync(); if (file == null) return;
            if (file.FileType.Equals(".svg", StringComparison.OrdinalIgnoreCase)) await Windows.Storage.FileIO.WriteTextAsync(file, svg());
            else
            {
                using var png = await RenderPng(element);
                using var output = await file.OpenAsync(Windows.Storage.FileAccessMode.ReadWrite);
                output.Size = 0;
                await Windows.Storage.Streams.RandomAccessStream.CopyAsync(png, output);
            }
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException) { }
    }
}

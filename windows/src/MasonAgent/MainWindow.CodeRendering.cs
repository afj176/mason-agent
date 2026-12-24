using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace Mason;

public sealed partial class MainWindow
{
    static readonly FontFamily CodeFont = new("Segoe UI Variable, Segoe UI");
    /// <summary>Open in Design on a reply's ```html block (design-tools.md §4.1); set by the session page.</summary>
    Action<string>? openHtmlInDesign;
    static readonly Regex ReplyBlock = new(@"(?m)^[ \t]*```[ \t]*(svg|html|xml)[ \t]*\r?\n(.*?)(?:(?<close>^[ \t]*```[ \t]*$)|\z)", RegexOptions.Singleline | RegexOptions.IgnoreCase);

    FrameworkElement CodeMarkdown(string value, Action<ChatArtifact>? preview = null, bool document = false)
    {
        // A reply's ```svg block draws as a still picture as it streams; an ```html block gets Open in Design.
        if (!document && value.Contains("```", StringComparison.Ordinal) && ReplyBlock.IsMatch(value))
        {
            var parts = new StackPanel { Spacing = 8 };
            int from = 0;
            foreach (Match m in ReplyBlock.Matches(value))
            {
                var language = m.Groups[1].Value.ToLowerInvariant();
                var text = m.Groups[2].Value;
                bool svg = language == "svg" || language == "xml" && text.TrimStart().StartsWith("<svg", StringComparison.OrdinalIgnoreCase);
                if (svg)
                {
                    if (m.Index > from && value[from..m.Index].Trim().Length > 0) parts.Children.Add(CodeMarkdownText(value[from..m.Index], preview, document));
                    parts.Children.Add(PictureOf(text, m.Groups["close"].Success));
                    from = m.Index + m.Length;
                }
                else if (language == "html" && m.Groups["close"].Success && openHtmlInDesign != null)
                {
                    parts.Children.Add(CodeMarkdownText(value[from..(m.Index + m.Length)], preview, document));
                    var html = text;
                    var open = new Button { Content = Mason.Code.CodeDesign.Words.OpenInDesign, Style = Token("MasonToolButton"), Height = 30 };
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(open, Mason.Code.CodeDesign.Words.OpenInDesign);
                    open.Click += (_, _) => openHtmlInDesign?.Invoke(html);
                    parts.Children.Add(open);
                    from = m.Index + m.Length;
                }
            }
            if (from < value.Length && value[from..].Trim().Length > 0) parts.Children.Add(CodeMarkdownText(value[from..], preview, document));
            return parts;
        }
        return CodeMarkdownText(value, preview, document);
    }

    /// <summary>The size an inline SVG is shown at: its width/height (or viewBox), fitted inside 560×420.</summary>
    static (double W, double H) SvgSize(string svg)
    {
        var tag = Regex.Match(svg, @"<svg\b[^>]*>", RegexOptions.IgnoreCase).Value;
        double Number(string name) { var m = Regex.Match(tag, @"\s" + name + @"\s*=\s*[""']?\s*([\d.]+)\s*(px)?[""'\s>]", RegexOptions.IgnoreCase); return m.Success && double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0; }
        double w = Number("width"), h = Number("height");
        var box = Regex.Match(tag, @"viewBox\s*=\s*[""']\s*[-\d.]+[\s,]+[-\d.]+[\s,]+([\d.]+)[\s,]+([\d.]+)", RegexOptions.IgnoreCase);
        if (box.Success && (w <= 0 || h <= 0))
        {
            double Side(string text) => double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var side) ? side : 0;
            double bw = Side(box.Groups[1].Value), bh = Side(box.Groups[2].Value);
            if (w > 0 && bw > 0) h = w * bh / bw; else if (h > 0 && bh > 0) w = h * bw / bh; else { w = bw; h = bh; }
        }
        if (!(w > 0 && h > 0 && w < 1e6 && h < 1e6)) { w = 320; h = 240; }
        double scale = Math.Min(1, Math.Min(560 / w, 420 / h));
        if (Math.Max(w, h) < 48) scale = 48 / Math.Max(w, h);
        return (Math.Round(w * scale), Math.Round(h * scale));
    }

    // Finished SVG blocks are drawn once by a hidden WebView2 (it draws everything an SVG can hold, text included) and
    // shown as a picture; a block still streaming uses SvgImageSource so it redraws at once as it grows.
    WebView2? svgPainter;
    readonly Dictionary<string, byte[]> svgPictures = [];
    Task svgQueue = Task.CompletedTask;

    async Task<byte[]?> PaintSvg(string svg, double w, double h, bool keep = true)
    {
        var key = Mason.Code.CodeProtocol.Hash(System.Text.Encoding.UTF8.GetBytes(w + "x" + h + ":" + svg));
        if (svgPictures.TryGetValue(key, out var done)) return done;
        var turn = new TaskCompletionSource<byte[]?>();
        var previous = svgQueue;
        svgQueue = turn.Task;
        await previous;
        try
        {
            if (svgPainter == null)
            {
                svgPainter = new WebView2 { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false, IsTabStop = false, DefaultBackgroundColor = Microsoft.UI.Colors.Transparent,
                    // The browser draws all the same, but the page itself is never seen: the title bar above it is see-through.
                    Opacity = 0 };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetAccessibilityView(svgPainter, Microsoft.UI.Xaml.Automation.Peers.AccessibilityView.Raw);
                Grid.SetRowSpan(svgPainter, 100); Grid.SetColumnSpan(svgPainter, 100);
                // Last, because a screen reader finds nothing of what comes after it.
                root.Children.Add(svgPainter);
                await svgPainter.EnsureCoreWebView2Async(await LocalBrowser("reply-webview"));
                var settings = svgPainter.CoreWebView2.Settings;
                settings.IsScriptEnabled = false; settings.AreDefaultContextMenusEnabled = false; settings.AreDevToolsEnabled = false; settings.IsWebMessageEnabled = false;
                svgPainter.CoreWebView2.NavigationStarting += (_, e) => { if (!e.Uri.StartsWith("data:", StringComparison.Ordinal) && e.Uri != "about:blank") e.Cancel = true; };
            }
            svgPainter.Width = w; svgPainter.Height = h;
            var loaded = new TaskCompletionSource();
            void Done(Microsoft.Web.WebView2.Core.CoreWebView2 _, Microsoft.Web.WebView2.Core.CoreWebView2NavigationCompletedEventArgs __) => loaded.TrySetResult();
            svgPainter.CoreWebView2.NavigationCompleted += Done;
            svgPainter.NavigateToString("<!doctype html><meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; img-src data:; style-src 'unsafe-inline'; font-src data:\"><style>html{color-scheme:light}html,body{margin:0;background:#fff;overflow:hidden}svg{display:block;width:100vw;height:100vh}</style>" + svg);
            await Task.WhenAny(loaded.Task, Task.Delay(5000));
            svgPainter.CoreWebView2.NavigationCompleted -= Done;
            await Task.Delay(60); // one frame for layout at the new size
            using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            await svgPainter.CoreWebView2.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, stream);
            var bytes = new byte[stream.Size];
            using (var read = stream.GetInputStreamAt(0).AsStreamForRead()) await read.ReadExactlyAsync(bytes);
            if (keep) svgPictures[key] = bytes;
            turn.SetResult(bytes);
            return bytes;
        }
        // Whatever went wrong, the next picture waits for this one's turn to end.
        catch (Exception) { turn.TrySetResult(null); return null; }
    }

    // While a block streams the thread may redraw it many times a second: the painter repaints at most once per 250 ms,
    // and the newest part-picture is shown at once so the picture never blanks between repaints.
    const int StreamRepaintMs = 250;
    DateTime lastStreamPaint = DateTime.MinValue;
    int streamGeneration;
    (byte[] Png, double W, double H)? lastStreamPicture;

    static async Task Show(Image image, byte[] png)
    {
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        await stream.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(png)); stream.Seek(0);
        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
        await bitmap.SetSourceAsync(stream);
        image.Source = bitmap;
    }

    /// <summary>A reply's ```svg block: its picture, or its source when it can't be drawn (review-fixes.md §10).</summary>
    FrameworkElement PictureOf(string source, bool finished)
    {
        var holder = new Border();
        void Failed() => holder.Child = UndrawnBlock("Picture", source.TrimEnd(), "svg");
        try
        {
            var svg = finished ? Mason.Code.CodeDesign.SafeSvg(source) : Mason.Code.CodeDesign.PartialSvg(source);
            if (finished && svg is not { Length: > 0 }) Failed(); else holder.Child = InlineSvg(svg, finished, Failed);
        }
        catch (Exception) { Failed(); }
        return holder;
    }

    /// <summary>An SVG drawn as a still picture in the thread (scripts and handlers already removed). It sits on a white
    /// sheet with a frame's border and shadow, as frames do on the canvas, so its own colours read the same in dark mode.</summary>
    FrameworkElement InlineSvg(string? svg, bool finished, Action failed)
    {
        var (w, h) = svg is { Length: > 0 } ? SvgSize(svg) : (80, 40);
        var image = new Image { Width = w, Height = h, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(image, "Picture from the reply");
        var sheet = new Border
        {
            Child = image, Background = new SolidColorBrush(Microsoft.UI.Colors.White), Padding = new Thickness(12),
            BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(46, 0, 0, 0)), CornerRadius = new CornerRadius(4),
            HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 4, 0, 8),
            Shadow = new ThemeShadow(), Translation = new System.Numerics.Vector3(0, 0, 12),
        };
        if (svg is not { Length: > 0 }) return sheet;
        async void Load()
        {
            try
            {
                if (finished)
                {
                    streamGeneration++; // the finished picture replaces any repaint still waiting
                    if (await PaintSvg(svg, w, h) is { } png) await Show(image, png); else failed();
                    return;
                }
                int generation = ++streamGeneration;
                if (lastStreamPicture is { } shown && shown.W == w && shown.H == h) await Show(image, shown.Png);
                var wait = StreamRepaintMs - (DateTime.UtcNow - lastStreamPaint).TotalMilliseconds;
                if (wait > 0) await Task.Delay(TimeSpan.FromMilliseconds(wait));
                if (generation != streamGeneration) return; // a newer part (or the finished block) came in meanwhile
                lastStreamPaint = DateTime.UtcNow;
                if (await PaintSvg(svg, w, h, keep: false) is { } part)
                {
                    lastStreamPicture = (part, w, h);
                    await Show(image, part);
                }
            }
            catch (Exception) { if (finished) AfterDrawing(image, failed); }
        }
        Load();
        return sheet;
    }

    FrameworkElement CodeMarkdownText(string value, Action<ChatArtifact>? preview, bool document)
    {
        var body = ChatMarkdown(value, preview, replyWorkspace?.Invoke(), openReplyFile);
        void Style(DependencyObject item)
        {
            if (item is RichTextBlock text)
            {
                text.FontFamily = text.FontFamily.Source.Contains("Cascadia", StringComparison.Ordinal) ? text.FontFamily : CodeFont;
                if (text.FontSize == 15) text.FontSize = 16;
                if (document) text.FontSize = text.FontSize switch { 27 => 32, 22 => 25, 19 => 21, _ => text.FontSize };
                text.LineHeight = text.FontSize * 1.45;
            }
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(item); i++) Style(VisualTreeHelper.GetChild(item, i));
        }
        body.Loaded += (_, _) => Style(body); return body;
    }
    static RichTextBlock CodeSource(string value, double size = 13)
    {
        var text = new RichTextBlock { FontFamily = new FontFamily("Cascadia Code, Consolas"), FontSize = size, LineHeight = size * 1.5, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.NoWrap };
        var paragraph = new Paragraph(); text.Blocks.Add(paragraph);
        const string pattern = "(\"(?:\\\\.|[^\"\\\\])*\"|'[^'\\r\\n]*'|//[^\\n]*|#[^\\n]*|\\b(?:using|async|await|return|yield|for|foreach|if|else|var|int|string|public|private|class|void|new|const|let|function|def|import|from|raise|with|try|except|True|False|None|null|true|false)\\b|\\b\\d+(?:\\.\\d+)?\\b)";
        int offset = 0;
        foreach (Match match in Mason.Code.RichText.Matches(new Regex(pattern, RegexOptions.None, Mason.Code.RichText.Time), value))
        {
            if (match.Index > offset) paragraph.Inlines.Add(new Run { Text = value[offset..match.Index] });
            var run = new Run { Text = match.Value }; paragraph.Inlines.Add(run);
            void Theme()
            {
                if (new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast) { run.ClearValue(TextElement.ForegroundProperty); return; }
                bool dark = text.ActualTheme == ElementTheme.Dark; string token = match.Value;
                var color = token.StartsWith('#') || token.StartsWith("//") ? dark ? "8DA2A9" : "61717B" : token.StartsWith('"') || token.StartsWith('\'') ? dark ? "E2B995" : "9E481A" : char.IsDigit(token[0]) ? dark ? "BBA6E3" : "7753A1" : ThemePalette.Tokens(dark).Accent.ToString("X6");
                run.Foreground = new SolidColorBrush(Windows.UI.Color.FromArgb(255, Convert.ToByte(color[..2], 16), Convert.ToByte(color[2..4], 16), Convert.ToByte(color[4..], 16)));
            }
            text.Loaded += (_, _) => Theme(); text.ActualThemeChanged += (_, _) => Theme(); offset = match.Index + match.Length;
        }
        paragraph.Inlines.Add(new Run { Text = value[offset..] }); return text;
    }
}

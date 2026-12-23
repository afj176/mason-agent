using System.Data;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;

namespace Mason;

public sealed partial class MainWindow
{
    static Button ChatIcon(string name, string glyph, RoutedEventHandler action)
    {
        var button = new Button { Content = new FontIcon { Glyph = glyph, FontSize = 16 }, Padding = new Thickness(9), MinWidth = 34, MinHeight = 34 };
        button.Click += action; Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, name); ToolTipService.SetToolTip(button, name); return button;
    }
    /// <summary>
    /// Appends new message containers so they slide in (Fluent.Live: add/delete and reposition transitions) without
    /// replaying the messages already shown. The existing children are laid out first, so only these count as added.
    /// The caller clears <c>ChildrenTransitions</c> before its next full rebuild.
    /// </summary>
    static void AppendMessages(Panel panel, params UIElement[] items)
    {
        panel.UpdateLayout();
        Fluent.Live(panel);
        foreach (var item in items) panel.Children.Add(item);
    }
    static void ChatCopy(string value) { var data = new DataPackage(); data.SetText(value); Clipboard.SetContent(data); }
    // Chat and Code share the brand surface so message cards, code blocks and composers match.
    static Border ChatSurface(UIElement content, Thickness? padding = null) => BrandSurface(content, padding);
    static RichTextBlock ChatInline(string value, double size = 15, bool code = false)
    {
        var view = new RichTextBlock { FontSize = size, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap, LineHeight = size * 1.55 };
        var paragraph = new Paragraph(); view.Blocks.Add(paragraph);
        if (code)
        {
            view.FontFamily = new FontFamily("Cascadia Code, Consolas");
            var pattern = @"(""(?:\\.|[^""\\])*""|'[^'\r\n]*'|\b(?:using|async|await|return|yield|for|foreach|if|else|var|int|string|public|private|class|void|new|const|let|function|def|import|from|SELECT|FROM|WHERE|true|false|null)\b|//[^\n]*|\b\d+(?:\.\d+)?\b)";
            int start = 0;
            foreach (Match match in Mason.Code.RichText.Matches(new Regex(pattern, RegexOptions.None, Mason.Code.RichText.Time), value))
            {
                if (match.Index > start) paragraph.Inlines.Add(new Run { Text = value[start..match.Index] });
                var run = new Run { Text = match.Value };
                void Color() { run.Foreground = new SolidColorBrush(new Windows.UI.ViewManagement.AccessibilitySettings().HighContrast ? new Windows.UI.ViewManagement.UISettings().UIElementColor(Windows.UI.ViewManagement.UIElementType.WindowText) : view.ActualTheme == ElementTheme.Dark ? Windows.UI.Color.FromArgb(255, 195, 194, 255) : Windows.UI.Color.FromArgb(255, 72, 73, 168)); }
                view.ActualThemeChanged += (_, _) => Color(); view.Loaded += (_, _) => Color(); paragraph.Inlines.Add(run); start = match.Index + match.Length;
            }
            paragraph.Inlines.Add(new Run { Text = value[start..] }); return view;
        }
        // Bold, italic, inline code and links (RichInline), the same in paragraphs, lists and table cells.
        foreach (var span in Mason.Code.RichInline.Spans(value))
        {
            switch (span.Kind)
            {
                case Mason.Code.RichInlineKind.Bold: { var bold = new Bold(); bold.Inlines.Add(new Run { Text = span.Text }); paragraph.Inlines.Add(bold); break; }
                case Mason.Code.RichInlineKind.Italic: { var italic = new Italic(); italic.Inlines.Add(new Run { Text = span.Text }); paragraph.Inlines.Add(italic); break; }
                case Mason.Code.RichInlineKind.Code: paragraph.Inlines.Add(new Run { Text = span.Text, FontFamily = new FontFamily("Cascadia Code, Consolas") }); break;
                case Mason.Code.RichInlineKind.Link when Uri.TryCreate(span.Url, UriKind.Absolute, out var uri):
                {
                    var link = new Hyperlink(); link.Inlines.Add(new Run { Text = span.Text });
                    // Windows takes fewer addresses than .NET does; one it refuses stays as its words.
                    try { link.NavigateUri = uri; } catch (Exception) { paragraph.Inlines.Add(new Run { Text = span.Text }); break; }
                    paragraph.Inlines.Add(link); break;
                }
                default: paragraph.Inlines.Add(new Run { Text = span.Text }); break;
            }
        }
        return view;
    }
    FrameworkElement ChatMarkdown(string markdown, Action<ChatArtifact>? preview = null, string? workspace = null, Action<string, int?>? openFile = null)
    {
        var body = new StackPanel { Spacing = 13 };
        foreach (var block in ChatContent.Blocks(markdown))
        {
            // Each block on its own: one that can't be drawn shows its source, the others are as usual (review-fixes.md §10).
            int before = body.Children.Count;
            try { Add(block); }
            catch (Exception) { while (body.Children.Count > before) body.Children.RemoveAt(before); body.Children.Add(UndrawnBlock(block)); }
        }
        return body;
        void Add(ChatBlock block)
        {
            if (block.Kind == "code")
            {
                // rich-replies.md: every block is a card. Charts and diagrams are drawn; code carries its file or language.
                var fence = Mason.Code.RichFence.Parse(block.Info.Length > 0 ? block.Info : block.Language, block.Before);
                body.Children.Add(fence.Language switch
                {
                    "chart" => ChartBlock(block, preview),
                    "mermaid" => DiagramBlock(block, preview),
                    _ => CodeBlock(block, preview, workspace, openFile)
                });
                return;
            }
            if (block.Kind == "table") { body.Children.Add(TableBlock(block, preview)); return; }
            if (block.Kind == "text" && PictureBlock(block, workspace, openFile) is { } picture) { body.Children.Add(picture); return; }
            if (block.Kind == "list")
            {
                // Marker column, then the item's text with its inline code, bold and links; nesting indents the row.
                // A nested row starts where its parent's text starts, whether the parent had a bullet or a number.
                var list = new StackPanel { Spacing = 5 }; var textStart = new double[8];
                // An item whose text has not streamed yet ("- ") shows nothing rather than a lone marker.
                foreach (var item in Mason.Code.MarkdownList.Items(block.Text).Where(i => i.Text.Length > 0))
                {
                    double left = item.Depth == 0 ? 0 : textStart[item.Depth - 1], markerWidth = item.Ordered ? 26 : 12;
                    textStart[item.Depth] = left + markerWidth + 8;
                    var row = new Grid { Margin = new Thickness(left, 0, 0, 0), ColumnSpacing = 8 };
                    row.ColumnDefinitions.Add(new() { Width = new GridLength(markerWidth) });
                    row.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
                    var marker = ChatInline(item.Marker); marker.IsTextSelectionEnabled = false; marker.Opacity = .75;
                    if (item.Ordered) marker.TextAlignment = TextAlignment.Right;
                    var text = ChatInline(item.Text); Grid.SetColumn(text, 1);
                    row.Children.Add(marker); row.Children.Add(text); list.Children.Add(row);
                }
                body.Children.Add(list); return;
            }
            double font = block.Kind switch { "h1" => 27, "h2" => 22, "h3" => 19, "h4" or "h5" or "h6" => 17, _ => 15 };
            var content = ChatInline(block.Text, font);
            if (block.Kind.StartsWith('h')) content.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
            if (block.Kind == "quote") { var quote = new Border { Child = content, BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(14, 5, 0, 5) }; void Rule() => quote.BorderBrush = AccentBrush(quote.ActualTheme == ElementTheme.Dark); quote.Loaded += (_, _) => Rule(); quote.ActualThemeChanged += (_, _) => Rule(); body.Children.Add(quote); }
            else body.Children.Add(content);
        }
    }
}

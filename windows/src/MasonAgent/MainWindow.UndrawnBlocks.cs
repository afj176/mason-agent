using Mason.Code;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Mason;

/// <summary>
/// A block of a reply that can't be read or drawn (docs/design/review-fixes.md §10): its source in a code box with one muted
/// line under it, and the blocks around it as usual. This holds for a block that fails while it is made and for one that fails
/// later, when it gets its size or the theme changes. An error nobody catches there closes the app.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>Set while the end of a reply that is still arriving is drawn. Half a chart isn't a broken chart, so its source shows without the line.</summary>
    static bool arriving;

    static TextBlock BlockNote(string text) => new() { Text = text, FontSize = 12, Style = Token("MasonCaptionTertiary"), Margin = new Thickness(12, 0, 12, 10), TextWrapping = TextWrapping.Wrap };

    static FrameworkElement UndrawnBody(string source, string language)
    {
        FrameworkElement code;
        try { code = CodeBody(source, language); }
        // Colouring is the only thing in a code box that depends on what is in it.
        catch (Exception) { code = new TextBlock { Text = source, FontFamily = new FontFamily("Cascadia Code, Consolas"), FontSize = 13, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Margin = new Thickness(12, 10, 12, 10) }; }
        var body = new StackPanel(); body.Children.Add(code);
        if (!arriving) body.Children.Add(BlockNote(RichReplies.Undrawn));
        return body;
    }

    static Border UndrawnBlock(string label, string source, string language) => BlockCard(label, UndrawnBody(source, language), null, ("Copy", _ => ChatCopy(source)));

    static Border UndrawnBlock(ChatBlock block)
    {
        if (block.Kind != "code") return UndrawnBlock(block.Kind == "table" ? "Table" : "Text", block.Text, "markdown");
        string language = block.Language.Split(' ', 2)[0];
        return UndrawnBlock(language switch { "chart" => "Chart", "mermaid" => "Diagram", "" => "Code", _ => language }, block.Text, language == "chart" ? "json" : language);
    }

    /// <summary>A whole message, or what opens under a step. What fails in it stays in it, and the rest of the conversation shows.</summary>
    static FrameworkElement Drawn(Func<FrameworkElement> draw, string text)
    {
        try { return draw(); }
        catch (Exception) { return UndrawnBlock("Text", text, "markdown"); }
    }

    /// <summary>A block that failed after it was shown: its card becomes the source's.</summary>
    static void Undraw(Border card, ChatBlock block)
    {
        var undrawn = UndrawnBlock(block); var inside = undrawn.Child;
        undrawn.Child = null; card.Child = inside;
        AutomationProperties.SetName(card, AutomationProperties.GetName(undrawn));
    }

    /// <summary>Drawing done in an event of the window. When it fails, <paramref name="failed"/> runs once the event is over.</summary>
    static void DrawLater(FrameworkElement view, Action draw, Action? failed)
    {
        try { draw(); }
        catch (Exception) { AfterDrawing(view, failed); }
    }
    static void AfterDrawing(FrameworkElement view, Action? failed)
    {
        if (failed != null) view.DispatcherQueue.TryEnqueue(() => { try { failed(); } catch (Exception) { } });
    }
}

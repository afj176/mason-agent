using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Mason.Code;

/// <summary>The readable text of a web page, read once from start to end, so a page with thousands of tags that never close
/// takes no longer than any other page of its size (docs/design/review-fixes.md §25).</summary>
internal static partial class CodePageText
{
    static readonly HashSet<string> Dropped = new(StringComparer.Ordinal) { "script", "style", "noscript", "svg", "head", "nav", "footer", "template", "iframe" };
    static readonly HashSet<string> Blocks = new(StringComparer.Ordinal) { "br", "hr", "p", "div", "section", "article", "main", "header", "aside", "ul", "ol", "li", "table", "tr", "blockquote", "pre", "dl", "dt", "dd", "figure", "figcaption", "form" };
    [GeneratedRegex(@"\bhref\s*=\s*(""([^""]*)""|'([^']*)')", RegexOptions.IgnoreCase)] private static partial Regex Href();
    [GeneratedRegex(@"\s+")] private static partial Regex Space();
    [GeneratedRegex(@"[ \t\f\v\u00a0]+")] private static partial Regex Gap();

    /// <summary>Script, style, noscript, svg, head, nav and footer dropped; headings as # lines, list items as "- ", links as
    /// [text](absolute url); entities decoded and whitespace collapsed.</summary>
    public static string Read(string html, Uri page, out string title)
    {
        title = Title(html);
        var output = new StringBuilder(html.Length / 4);
        // A dropped element is taken out again, with all it held, when its end comes. One that never ends hides nothing.
        var hidden = new Stack<(string Name, int At, int Link, string Href, int Heading, int Level)>();
        var open = new Dictionary<string, int>(StringComparer.Ordinal);
        int link = -1, heading = -1, level = 0; string href = "";
        bool comments = true; var endless = new HashSet<string>(StringComparer.Ordinal);
        // What was written since a link or a heading began, as one line, taken out so it can be written again with its marks.
        string Since(int from)
        {
            var text = Line(output.ToString(from, output.Length - from)); output.Length = from;
            while (hidden.TryPeek(out var top) && top.At >= from) { hidden.Pop(); open[top.Name]--; }
            return text;
        }
        void EndLink()
        {
            if (link < 0) return;
            var text = Since(link); link = -1;
            if (text.Length > 0) output.Append('[').Append(text).Append("](").Append(href).Append(')');
        }
        for (int at = 0; at < html.Length;)
        {
            int start = html.IndexOf('<', at);
            if (start < 0) start = html.Length;
            if (start > at) output.Append(WebUtility.HtmlDecode(html[at..start]));
            if (start == html.Length) break;
            char next = start + 1 < html.Length ? html[start + 1] : ' ';
            if (!char.IsAsciiLetter(next) && next is not ('/' or '!' or '?')) { output.Append('<'); at = start + 1; continue; } // "a < b"
            if (comments && string.CompareOrdinal(html, start, "<!--", 0, 4) == 0)
            {
                int over = html.IndexOf("-->", start + 4, StringComparison.Ordinal);
                if (over >= 0) { output.Append(' '); at = over + 3; continue; }
                comments = false; // no later one ends either
            }
            int close = html.IndexOf('>', start);
            if (close < 0) { output.Append(WebUtility.HtmlDecode(html[start..])); break; }
            at = close + 1;
            bool end = next == '/'; int from = start + (end ? 2 : 1), to = from;
            while (to < close && char.IsAsciiLetterOrDigit(html[to])) to++;
            var name = html[from..to].ToLowerInvariant();
            if (Dropped.Contains(name))
            {
                if (end)
                {
                    if (open.GetValueOrDefault(name) == 0) continue;
                    while (true)
                    {
                        var top = hidden.Pop(); open[top.Name]--;
                        if (top.Name != name) continue;
                        (_, output.Length, link, href, heading, level) = top; break;
                    }
                }
                else if (html[close - 1] == '/') { /* it holds nothing */ }
                else if (name is "script" or "style")
                {
                    // What they hold is code, not tags: only their own end counts.
                    int over = endless.Contains(name) ? -1 : html.IndexOf("</" + name, at, StringComparison.OrdinalIgnoreCase);
                    if (over >= 0) over = html.IndexOf('>', over);
                    if (over >= 0) at = over + 1; else endless.Add(name);
                }
                else { hidden.Push((name, output.Length, link, href, heading, level)); open[name] = open.GetValueOrDefault(name) + 1; }
                output.Append(' ');
            }
            else if (name == "a")
            {
                EndLink(); output.Append(' ');
                if (!end && Target(html[to..close], page) is { Length: > 0 } target) { link = output.Length; href = target; }
            }
            else if (Level(name) is > 0 and var marks)
            {
                if (end && heading >= 0)
                {
                    if (link >= heading) EndLink();
                    var text = Since(heading);
                    if (text.Length > 0) output.Append('#', level).Append(' ').Append(text);
                }
                output.Append("\n\n"); level = marks;
                heading = end || link >= 0 ? -1 : output.Length; // inside a link only its words count
            }
            else if (name == "li" && !end) output.Append(link < 0 ? "\n- " : "\n");
            else if (name is "td" or "th") output.Append(' ');
            else if (Blocks.Contains(name)) output.Append('\n');
        }
        return Collapse(output.ToString());
    }
    static int Level(string name) => name.Length == 2 && name[0] == 'h' && name[1] is >= '1' and <= '6' ? name[1] - '0' : 0;

    static string Title(string html)
    {
        int open = html.IndexOf("<title", StringComparison.OrdinalIgnoreCase);
        while (open >= 0 && open + 6 < html.Length && char.IsAsciiLetterOrDigit(html[open + 6])) open = html.IndexOf("<title", open + 6, StringComparison.OrdinalIgnoreCase);
        int start = open < 0 ? -1 : html.IndexOf('>', open), end = start < 0 ? -1 : html.IndexOf("</title", start, StringComparison.OrdinalIgnoreCase);
        return end < 0 ? "" : Inline(html[(start + 1)..end]);
    }
    /// <summary>Where a link leads, or nothing when a reader cannot follow it.</summary>
    static string Target(string attributes, Uri page)
    {
        var href = Href().Match(attributes) is { Success: true } h ? WebUtility.HtmlDecode(h.Groups[2].Success ? h.Groups[2].Value : h.Groups[3].Value).Trim() : "";
        return href.Length == 0 || href.StartsWith('#') || href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase) || !Uri.TryCreate(page, href, out var target) ||
            target.Scheme is not ("http" or "https") ? "" : target.AbsoluteUri;
    }
    static string Line(string text) => Space().Replace(text, " ").Trim();

    /// <summary>A fragment as one line: its tags removed, its entities decoded.</summary>
    public static string Inline(string html)
    {
        var text = new StringBuilder(html.Length);
        for (int at = 0; at < html.Length;)
        {
            int start = html.IndexOf('<', at), close = start < 0 ? -1 : html.IndexOf('>', start);
            if (close < 0) { text.Append(html, at, html.Length - at); break; }
            text.Append(html, at, start - at); at = close + 1;
        }
        return Line(WebUtility.HtmlDecode(text.ToString()));
    }

    /// <summary>Spaces and tabs collapsed within a line, empty list markers removed, at most one blank line in a row.</summary>
    public static string Collapse(string text)
    {
        var output = new StringBuilder(text.Length); int blank = 0; bool afterItem = false;
        foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var line = Gap().Replace(raw, " ").Trim();
            if (line.Length == 0 || line == "-") { blank++; continue; }
            bool item = line.StartsWith("- ", StringComparison.Ordinal);
            if (output.Length > 0) output.Append(blank > 0 && !(item && afterItem) ? "\n\n" : "\n");
            output.Append(line); blank = 0; afterItem = item;
        }
        return output.ToString();
    }
}

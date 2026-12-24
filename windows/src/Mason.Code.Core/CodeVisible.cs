using System.Globalization;
using System.Text;

namespace Mason.Code;

/// <summary>
/// Text from the model or a project as it can be shown (docs/design/review-fixes.md §22). A terminal acts on control
/// characters, and some marks turn the text after them around, so a line could look like another one. Each of them shows as
/// a sign of its own; line breaks, tabs and all other text stay as they are.
/// </summary>
public static class CodeVisible
{
    public static string Text(string? text)
    {
        if (text == null) return "";
        StringBuilder? shown = null; int from = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is >= ' ' and < '\x7f' or '\n' or '\t' || c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') continue;
            var sign = c < ' ' ? ((char)(0x2400 + c)).ToString() : c == '\x7f' ? "\u2421"
                : c is >= '\x80' and < '\xa0' or >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069' ? "<U+" + ((int)c).ToString("X4") + ">" : null;
            if (sign == null) continue;
            (shown ??= new(text.Length + 16)).Append(text, from, i - from).Append(sign); from = i + 1;
        }
        return shown == null ? text : shown.Append(text, from, text.Length - from).ToString();
    }

    /// <summary>The same on one line: line breaks and tabs show as signs too. For a name or a label.</summary>
    public static string Line(string? text) => Text(text).Replace("\r\n", "\u240a").Replace('\n', '\u240a').Replace('\t', ' ');

    /// <summary>The same in lines of at most this many columns, broken at a blank where there is one. Nothing is left out,
    /// and a line that goes on is indented.</summary>
    public static IEnumerable<string> Wrap(string? text, int width)
    {
        foreach (var line in Text(text).ReplaceLineEndings("\n").Split('\n'))
        {
            int from = 0;
            while (true)
            {
                string lead = from > 0 ? "  " : ""; int at = from, used = lead.Length, blank = 0;
                while (at < line.Length)
                {
                    int columns = Columns(line, at);
                    if (used + columns > width && at > from) break;
                    if (line[at] == ' ') blank = at;
                    used += columns; at += StringInfo.GetNextTextElementLength(line, at);
                }
                if (at >= line.Length) { yield return lead + line[from..]; break; }
                int end = line[at] == ' ' ? at + 1 : blank > from ? blank + 1 : at;
                yield return lead + line[from..end]; from = end;
            }
        }
    }

    /// <summary>The columns a terminal gives the character here: two for Chinese, Japanese, Korean and most pictures.</summary>
    static int Columns(string line, int at) => line[at] == '\t' ? 8 : (char.IsSurrogatePair(line, at) ? char.ConvertToUtf32(line, at) : line[at])
        is >= 0x1100 and <= 0x115f or >= 0x2e80 and <= 0xa4cf or >= 0xac00 and <= 0xd7a3 or >= 0xf900 and <= 0xfaff or >= 0xfe30 and <= 0xfe6f or >= 0xff00 and <= 0xff60 or >= 0xffe0 and <= 0xffe6
        or >= 0x1f300 and <= 0x1faff or >= 0x20000 and <= 0x3fffd ? 2 : 1;

    /// <summary>Text on its way to a terminal. Mason writes its own colours with <paramref name="mark"/> in place of the
    /// escape character, and only those become escapes again. The terminal picks another mark on every start, so no text can
    /// know it.</summary>
    public static string Print(string text, char mark)
    {
        var shown = Text(text);
        if (!shown.Contains(mark)) return shown;
        var printed = new StringBuilder(shown);
        for (int i = 0; i < shown.Length; i++)
        {
            if (shown[i] != mark || i + 1 == shown.Length || shown[i + 1] != '[') continue;
            int end = i + 2;
            while (end < shown.Length && (char.IsAsciiDigit(shown[end]) || shown[end] == ';')) end++;
            if (end < shown.Length && shown[end] == 'm') printed[i] = '\x1b';
        }
        return printed.ToString();
    }
}

using System.Runtime.InteropServices;
using System.Text;

// This is the Windows CLI: it uses the Windows engine and data protection throughout.
[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]

/// <summary>Styled, thread-safe terminal output with one transient status line. Falls back to plain text when output is redirected or NO_COLOR is set.</summary>
internal static class Term
{
    static readonly object Gate = new();
    static string status = "";
    public static bool Styled { get; private set; }
    /// <summary>The console understands escape sequences (cursor movement), whether or not NO_COLOR turned colour off.</summary>
    public static bool Ansi { get; private set; }
    public static bool Interactive => !Console.IsInputRedirected && !Console.IsOutputRedirected;
    public static int Width { get { try { return Math.Clamp(Console.WindowWidth, 40, 200); } catch (IOException) { return 100; } } }

    public static void Start()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (!Console.IsInputRedirected) Console.InputEncoding = Encoding.UTF8;
        Ansi = !Console.IsOutputRedirected;
        if (Ansi && OperatingSystem.IsWindows())
        {
            // Older console hosts only interpret escape sequences after this mode is set.
            var handle = GetStdHandle(-11);
            Ansi = GetConsoleMode(handle, out var mode) && (((mode & 4) != 0) || SetConsoleMode(handle, mode | 4));
        }
        Styled = Ansi && Environment.GetEnvironmentVariable("NO_COLOR") is null or "";
        Mode = Mason.Code.ThemeFamilies.SavedMode(global::Interactive.DataHome());
        UseTheme(Mason.Code.ThemeFamilies.Saved(global::Interactive.DataHome()));
    }

    /// <summary>Light, Dark or Default (follow the terminal), shared with Mason Agent's Appearance mode.</summary>
    public static string Mode { get; set; } = "Default";

    /// <summary>The theme family chosen in Mason Agent's Appearance (appearance.json), used for the accent colour.</summary>
    public static Mason.Code.ThemeFamily Theme { get; private set; } = Mason.Code.ThemeFamilies.Default;

    /// <summary>
    /// A light terminal background gets the family's light-mode accent. COLORFGBG ("15;0") is the only widely set hint;
    /// without it the terminal is taken to be dark, as most are.
    /// </summary>
    static bool LightBackground => Environment.GetEnvironmentVariable("COLORFGBG") is { } colors
        && int.TryParse(colors.Split(';')[^1], out var background) && background is 7 or 15;

    public static void UseTheme(Mason.Code.ThemeFamily family)
    {
        Theme = family;
        var tokens = family.For(dark: Mode switch { "Light" => false, "Dark" => true, _ => !LightBackground });
        static string Rgb(uint c) => $"{(c >> 16) & 0xFF};{(c >> 8) & 0xFF};{c & 0xFF}";
        Accent = $"\x1b[38;2;{Rgb(tokens.Accent)}m";
        Selected = $"\x1b[48;2;{Rgb(tokens.Accent)}m\x1b[38;2;{Rgb(tokens.OnAccent)}m\x1b[1m";
    }

    public const string Reset = "\x1b[0m", Bold = "\x1b[1m", Dim = "\x1b[2m", Italic = "\x1b[3m";
    public static string Accent { get; private set; } = "\x1b[38;2;180;184;255m";
    public static string Selected { get; private set; } = "\x1b[48;2;180;184;255m\x1b[38;2;21;27;48m\x1b[1m";
    public const string Green = "\x1b[38;2;120;200;140m", Red = "\x1b[38;2;240;120;120m", Yellow = "\x1b[38;2;230;190;110m", Cyan = "\x1b[38;2;130;190;220m";
    public static string Paint(string style, string text) => Styled && text.Length > 0 ? style + text + Reset : text;

    // Each redraw is one write (live-runs.md): the text is built first, wrapped in synchronized output so the terminal
    // paints it at once, then written to the console in a single call. No clear-then-draw flashes between writes.
    const string BeginFrame = "\x1b[?2026h", EndFrame = "\x1b[?2026l";
    static Stream? raw;
    static void Emit(StringBuilder frame)
    {
        if (frame.Length == 0) return;
        if (!Ansi) { Console.Out.Write(frame.ToString()); Console.Out.Flush(); return; }
        Console.Out.Flush();
        raw ??= Console.OpenStandardOutput();
        var bytes = Encoding.UTF8.GetBytes(BeginFrame + frame + EndFrame);
        raw.Write(bytes, 0, bytes.Length); raw.Flush();
    }
    static void Erase(StringBuilder frame) { if (status.Length > 0) frame.Append("\r\x1b[2K"); }
    static void Draw(StringBuilder frame) { if (status.Length > 0) frame.Append(Styled ? Dim + status + Reset : status); }
    static string NewLine => Ansi ? "\r\n" : Environment.NewLine;

    /// <summary>Writes complete lines above the status line.</summary>
    public static void Line(string text = "")
    {
        lock (Gate)
        {
            var frame = new StringBuilder(); Erase(frame);
            frame.Append(text).Append(NewLine);
            Draw(frame); Emit(frame);
        }
    }
    /// <summary>Writes several complete lines above the status line in one write.</summary>
    public static void Lines(IEnumerable<string> lines)
    {
        lock (Gate)
        {
            var frame = new StringBuilder(); Erase(frame);
            foreach (var line in lines) frame.Append(line).Append(NewLine);
            Draw(frame); Emit(frame);
        }
    }
    /// <summary>Writes text without a newline; the status line must be cleared by the caller's flow (prompts).</summary>
    public static void Write(string text)
    {
        lock (Gate) { var frame = new StringBuilder(); Erase(frame); status = ""; frame.Append(text); Emit(frame); }
    }
    /// <summary>Text straight through as it arrives, for output that is not a terminal.</summary>
    public static void Raw(string text) { lock (Gate) { Console.Out.Write(text); Console.Out.Flush(); } }
    /// <summary>Replaces the transient status line. An empty value removes it. Ignored when output is not a terminal; redrawn only when it changes.</summary>
    public static void Status(string text)
    {
        if (!Ansi) return;
        lock (Gate)
        {
            text = Clip(text.ReplaceLineEndings(" "), Width - 1);
            if (text == status) return;
            var frame = new StringBuilder(); Erase(frame);
            status = text; Draw(frame); Emit(frame);
        }
    }
    /// <summary>The spinner at about 8 frames a second, from the clock rather than a frame counter.</summary>
    public static string Spinner => "⠋⠙⠹⠸⠼⠴⠦⠧⠇⠏"[(int)(Environment.TickCount64 / 125 % 10)].ToString();
    /// <summary>Elapsed time at a fixed width, so the line does not shift as it ticks.</summary>
    public static string Clock(double seconds) { int s = Math.Max(0, (int)seconds); return (s < 60 ? s + "s" : $"{s / 60}m{s % 60:00}s").PadLeft(6); }
    static bool cursorHidden, hooked;
    /// <summary>Hides the cursor while a run draws, and shows it again after (also on exit).</summary>
    public static void Cursor(bool visible)
    {
        if (!Ansi) return;
        lock (Gate)
        {
            if (cursorHidden == !visible) return;
            if (!visible && !hooked) { hooked = true; AppDomain.CurrentDomain.ProcessExit += (_, _) => Cursor(true); Console.CancelKeyPress += (_, _) => Cursor(true); }
            cursorHidden = !visible; Emit(new StringBuilder(visible ? "\x1b[?25h" : "\x1b[?25l"));
        }
    }
    /// <summary>Draws a block of lines, replacing the block of <paramref name="previous"/> lines drawn just above. Returns its height. Needs <see cref="Ansi"/>.</summary>
    public static int Block(IReadOnlyList<string> lines, int previous)
    {
        lock (Gate)
        {
            var frame = new StringBuilder(); Erase(frame);
            if (previous > 0) frame.Append($"\x1b[{previous}A");
            foreach (var line in lines) frame.Append("\r\x1b[2K").Append(line).Append("\r\n");
            for (int i = lines.Count; i < previous; i++) frame.Append("\r\x1b[2K\n");
            if (previous > lines.Count) frame.Append($"\x1b[{previous - lines.Count}A");
            Draw(frame); Emit(frame);
            return lines.Count;
        }
    }

    static bool fullScreen;
    /// <summary>Takes the whole window, or gives it back with what was on it (also on exit).</summary>
    public static void FullScreen(bool on)
    {
        if (!Ansi || fullScreen == on) return;
        Cursor(!on);
        lock (Gate)
        {
            if (on && !screenHooked) { screenHooked = true; AppDomain.CurrentDomain.ProcessExit += (_, _) => FullScreen(false); }
            fullScreen = on; status = ""; Emit(new StringBuilder(on ? "\x1b[?1049h\x1b[2J" : "\x1b[?1049l"));
        }
    }
    static bool screenHooked;
    /// <summary>Draws a full screen from its first line, in one write and without scrolling.</summary>
    public static void Screen(IReadOnlyList<string> lines)
    {
        lock (Gate) { var frame = new StringBuilder("\x1b[H"); for (int i = 0; i < lines.Count; i++) frame.Append(i > 0 ? "\r\n" : "").Append(lines[i]).Append("\x1b[K"); frame.Append("\x1b[J"); Emit(frame); }
    }

    /// <summary>
    /// The app icon drawn with upper half blocks (two pixel rows per line) in 24-bit colour, one string per line.
    /// Empty when colour is off or the terminal is narrower than 80 columns.
    /// </summary>
    public static string[] Picture()
    {
        if (!Styled || Width < 80) return [];
        var lines = new string[PixelBear.Size / 2];
        for (int row = 0; row < lines.Length; row++)
        {
            var line = new StringBuilder();
            string top = PixelBear.Pixels[row * 2], bottom = PixelBear.Pixels[row * 2 + 1];
            for (int x = 0; x < PixelBear.Size; x++)
            {
                string upper = top.Substring(x * 6, 6), lower = bottom.Substring(x * 6, 6);
                static string Rgb(string hex) => $"{Convert.ToInt32(hex[..2], 16)};{Convert.ToInt32(hex[2..4], 16)};{Convert.ToInt32(hex[4..], 16)}";
                if (upper == "......" && lower == "......") line.Append(Reset).Append(' ');
                else if (lower == "......") line.Append(Reset).Append($"\x1b[38;2;{Rgb(upper)}m▀");
                else if (upper == "......") line.Append(Reset).Append($"\x1b[38;2;{Rgb(lower)}m▄");
                else line.Append($"\x1b[38;2;{Rgb(upper)}m\x1b[48;2;{Rgb(lower)}m▀");
            }
            lines[row] = line.Append(Reset).ToString();
        }
        return lines;
    }

    /// <summary>Clips to a display width, counting each UTF-16 unit as one column (sufficient for status and summaries).</summary>
    public static string Clip(string text, int width) => width < 2 || text.Length <= width ? text : text[..(width - 1)] + "…";

    /// <summary>Where charts and diagrams are saved (rich-replies.md §8); the project's .mason/out when unset.</summary>
    public static string? OutFolder { get; set; }

    /// <summary>
    /// Renders Markdown for a terminal: fenced code (coloured by language on a terminal), headings, bullet and numbered
    /// lists, bold and inline code, and tables as aligned columns (box rules only on a terminal). A chart or diagram
    /// block prints one line naming the SVG it was saved to, plus its source when the output is piped. Unknown syntax
    /// is left as written.
    /// </summary>
    public static IEnumerable<string> Markdown(string text, bool save = true)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd();
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                var info = line.TrimStart()[3..].Trim();
                string before = i > 0 ? lines[i - 1] : "";
                var body = new List<string>();
                while (++i < lines.Length && !lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal)) body.Add(lines[i].TrimEnd());
                foreach (var output in Fence(info, body, before, save)) yield return output;
                continue;
            }
            if (line.Contains('|') && i + 1 < lines.Length && System.Text.RegularExpressions.Regex.IsMatch(lines[i + 1], @"^\s*\|?\s*:?-{3,}:?\s*(\||$)"))
            {
                var table = new List<string> { line, lines[++i] };
                while (i + 1 < lines.Length && lines[i + 1].Contains('|') && lines[i + 1].Trim().Length > 0) table.Add(lines[++i]);
                Mason.Code.RichTable? parsed = null;
                try { parsed = Mason.Code.RichTables.Parse(string.Join('\n', table)); } catch (FormatException) { }
                if (parsed == null) { foreach (var row in table) yield return Inline(row); continue; }
                bool header = true;
                foreach (var column in parsed.Columns(Ansi, Math.Max(40, Width - 4)))
                {
                    var start = column.TrimStart();
                    bool rule = start.Length > 0 && "┌├└─".Contains(start[0]);
                    if (rule) { yield return Paint(Dim, column); continue; }
                    yield return header ? Paint(Bold, column) : column;
                    header = false;
                }
                continue;
            }
            var trimmed = line.TrimStart();
            if (System.Text.RegularExpressions.Regex.Match(trimmed, @"^!\[(?<alt>[^\]]*)\]\((?<src>[^)\s]+)[^)]*\)$") is { Success: true } picture)
            {
                var alt = picture.Groups["alt"].Value;
                yield return Paint(Accent, "▸ ") + "Picture " + (alt.Length > 0 ? "“" + alt + "” " : "") + Paint(Dim, picture.Groups["src"].Value);
                continue;
            }
            if (trimmed.StartsWith('#'))
            {
                yield return Paint(Bold + Accent, trimmed.TrimStart('#').Trim());
                continue;
            }
            string indent = line[..(line.Length - trimmed.Length)];
            if (Mason.Code.MarkdownList.TryItem(line, out int width, out var marker, out var item))
            {
                // Bullets and numbers as in the app: nested bullets change shape, numbers stay as written.
                yield return indent + Paint(Accent, char.IsDigit(marker[0]) ? marker[..^1] + "." : Mason.Code.MarkdownList.Bullet(width / 2)) + " " + Inline(item);
                continue;
            }
            yield return indent + Inline(trimmed);
        }
    }

    /// <summary>One fenced block: a chart or diagram as a saved SVG and one line, anything else as coloured code.</summary>
    static IEnumerable<string> Fence(string info, List<string> body, string before, bool save)
    {
        var fence = Mason.Code.RichFence.Parse(info, before);
        string source = string.Join('\n', body);
        string? note = null;
        if (fence.Language is "chart" or "mermaid")
        {
            bool chart = fence.Language == "chart";
            string title = chart ? "Chart" : "Diagram", svg = "", slug = "";
            try
            {
                if (chart) { var parsed = Mason.Code.RichCharts.Parse(source); title = parsed.Title; svg = Mason.Code.RichCharts.Svg(parsed); slug = Mason.Code.RichCharts.Slug(title.Length > 0 ? title : "chart"); }
                else
                {
                    var diagram = Mason.Code.Mermaid.Parse(source);
                    svg = Mason.Code.Mermaid.Svg(Mason.Code.Mermaid.Layout(diagram));
                    slug = "diagram-" + Mason.Code.RichCharts.Slug(string.Join(" ", diagram.Nodes.Take(3).Select(n => n.Label)));
                }
            }
            catch (FormatException e) { note = (chart ? "Couldn't draw this chart: " : "Couldn't draw this diagram: ") + e.Message; }
            catch (NotSupportedException) { note = Mason.Code.Mermaid.Unsupported; }
            if (note == null)
            {
                string? saved = null;
                if (save)
                {
                    try { saved = SaveOut(slug, svg); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { note = "Couldn't save it: " + e.Message; }
                }
                yield return Paint(Accent, "▸ ") + (chart ? "Chart “" + title + "”" : "Diagram") + (saved != null ? " saved to " + saved : "");
                // A terminal reader has the file; piped output keeps the source too, so nothing is lost.
                if (Ansi && note == null) yield break;
            }
        }
        yield return Paint(Dim, "  ┌─ " + Label(fence));
        foreach (var code in body)
            yield return Paint(Dim, "  │ ") + (Styled ? Colour(code, fence.Language) : code);
        yield return Paint(Dim, "  └─");
        if (note != null) yield return Paint(Dim, "  " + note);
    }

    static string Label(Mason.Code.RichFence fence) => fence.Path != null || fence.Language.Length > 0 ? fence.Label : "";

    static string Colour(string code, string language)
    {
        var line = new StringBuilder();
        foreach (var token in Mason.Code.RichCode.Tokens(code, language))
            line.Append(token.Kind switch
            {
                Mason.Code.RichTokenKind.Keyword => Paint("\x1b[38;2;197;155;224m", token.Text),
                Mason.Code.RichTokenKind.String => Paint(Green, token.Text),
                Mason.Code.RichTokenKind.Number => Paint("\x1b[38;2;232;160;127m", token.Text),
                Mason.Code.RichTokenKind.Comment => Paint(Dim, token.Text),
                Mason.Code.RichTokenKind.Function => Paint(Cyan, token.Text),
                _ => token.Text
            });
        return line.ToString();
    }

    /// <summary>Saves an SVG under .mason/out and returns its path as the reader would type it.</summary>
    static string SaveOut(string name, string svg)
    {
        var folder = OutFolder ?? Path.Combine(Environment.CurrentDirectory, ".mason", "out");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, (name.Length > 0 ? name : "picture") + ".svg");
        File.WriteAllText(path, svg);
        var root = Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(folder))) ?? folder;
        return Path.GetRelativePath(root, path).Replace('\\', '/');
    }

    static string Inline(string text)
    {
        if (!Styled) return text;
        var result = new StringBuilder(); int at = 0;
        while (at < text.Length)
        {
            if (text[at] == '`' && text.IndexOf('`', at + 1) is > 0 and var close)
            {
                result.Append(Cyan).Append(text, at + 1, close - at - 1).Append(Reset); at = close + 1; continue;
            }
            if (at + 1 < text.Length && text[at] == '*' && text[at + 1] == '*' && text.IndexOf("**", at + 2, StringComparison.Ordinal) is > 0 and var end)
            {
                result.Append(Bold).Append(text, at + 2, end - at - 2).Append(Reset); at = end + 2; continue;
            }
            result.Append(text[at++]);
        }
        return result.ToString();
    }

    [StructLayout(LayoutKind.Explicit, CharSet = CharSet.Unicode)]
    struct KeyRecord
    {
        [FieldOffset(0)] public ushort EventType;
        [FieldOffset(4)] public int KeyDown;
        [FieldOffset(8)] public ushort Repeat;
        [FieldOffset(10)] public ushort VirtualKey;
        [FieldOffset(12)] public ushort ScanCode;
        [FieldOffset(14)] public char Character;
        [FieldOffset(16)] public uint Control;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool WriteConsoleInputW(IntPtr handle, KeyRecord[] records, uint length, out uint written);

    /// <summary>Puts keys back into the console's input, in order, so the next ReadLine sees them as typed: a prompt's
    /// first key once Esc Esc was ruled out, or your message put back on the prompt line after /rewind.</summary>
    public static void Type(IEnumerable<ConsoleKeyInfo> keys)
    {
        if (Console.IsInputRedirected) return;
        var records = new List<KeyRecord>();
        foreach (var key in keys)
        {
            uint control = (key.Modifiers.HasFlag(ConsoleModifiers.Shift) ? 0x10u : 0) | (key.Modifiers.HasFlag(ConsoleModifiers.Control) ? 0x08u : 0) | (key.Modifiers.HasFlag(ConsoleModifiers.Alt) ? 0x02u : 0);
            foreach (int down in new[] { 1, 0 })
                records.Add(new KeyRecord { EventType = 1, KeyDown = down, Repeat = 1, VirtualKey = (ushort)key.Key, Character = key.KeyChar, Control = control });
        }
        if (records.Count > 0) WriteConsoleInputW(GetStdHandle(-10), records.ToArray(), (uint)records.Count, out _);
    }
    public static void Type(string text) => Type(text.ReplaceLineEndings(" ").Trim().Select(c => new ConsoleKeyInfo(c, 0, false, false, false)));

    [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int id);
    [DllImport("kernel32.dll")] static extern bool GetConsoleMode(IntPtr handle, out uint mode);
    [DllImport("kernel32.dll")] static extern bool SetConsoleMode(IntPtr handle, uint mode);
}

using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mason.Code;

// Rich replies (docs/design/rich-replies.md): the data behind tables, charts, diagrams and code headers, shared by the
// app (which draws them natively) and mason (which prints tables as columns and saves charts and diagrams as SVG).
// Nothing here runs generated code; every block is parsed as data.

/// <summary>How much one block may hold and still be drawn (docs/design/review-fixes.md §10). Past these it shows as its
/// source, so no block can hold up the window or the terminal.</summary>
public static class RichLimits
{
    /// <summary>A chart draws numbers up to this, above and below zero.</summary>
    public const double Number = 1e15;
    /// <summary>A chart: labels (or points in a line) and series.</summary>
    public const int Points = 500, Series = 12;
    /// <summary>A diagram: a flowchart's boxes and arrows, a sequence's participants and messages, the characters of one label, one line and the whole.</summary>
    public const int Boxes = 60, Arrows = 200, Participants = 12, Messages = 80, Label = 300, Line = 2_000, Source = 20_000;
    /// <summary>A table: its columns, and the cells drawn in the reply and in Preview. Past those the first rows show, and how many there are.</summary>
    public const int Columns = 50, Cells = 4_000, PreviewCells = 5_000;
    /// <summary>Code: the lines and characters that are coloured. Past these it shows in one colour.</summary>
    public const int CodeLines = 1_000, CodeCharacters = 80_000;

    /// <summary>How many of a table's rows are drawn, at most <paramref name="most"/>.</summary>
    public static int Rows(RichTable table, int most, int cells) => Math.Min(Math.Min(most, table.Rows.Length), Math.Max(1, cells / Math.Max(1, table.Header.Length)));
}

/// <summary>A Markdown pipe table: header, rows and which columns hold numbers.</summary>
public sealed record RichTable(string[] Header, string[][] Rows)
{
    /// <summary>A column is numeric when every non-empty cell reads as a number ($, %, commas and units allowed).</summary>
    public bool Numeric(int column) => Rows.Any(r => column < r.Length && r[column].Trim().Length > 0)
        && Rows.All(r => column >= r.Length || r[column].Trim().Length == 0 || RichTables.Number(r[column]) != null);

    /// <summary>The table as Markdown, as Copy puts it on the clipboard.</summary>
    public string Markdown()
    {
        var text = new StringBuilder();
        text.Append("| ").Append(string.Join(" | ", Header)).Append(" |\n");
        text.Append("|").Append(string.Join("|", Header.Select((_, i) => Numeric(i) ? " ---: " : " --- "))).Append("|\n");
        foreach (var row in Rows) text.Append("| ").Append(string.Join(" | ", Header.Select((_, i) => i < row.Length ? row[i] : ""))).Append(" |\n");
        return text.ToString();
    }

    /// <summary>The table as CSV (Shift+Copy), cells as plain text: no ** or ` markers.</summary>
    public string Csv()
    {
        static string Cell(string value) { value = RichInline.Plain(value); return value.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value; }
        var text = new StringBuilder();
        text.Append(string.Join(",", Header.Select(Cell))).Append("\r\n");
        foreach (var row in Rows) text.Append(string.Join(",", Header.Select((_, i) => Cell(i < row.Length ? row[i] : "")))).Append("\r\n");
        return text.ToString();
    }

    /// <summary>Aligned columns for a terminal: numbers to the right; box rules only when <paramref name="rules"/>.</summary>
    public IEnumerable<string> Columns(bool rules, int maxWidth = 120)
    {
        int n = Header.Length; var numeric = Enumerable.Range(0, n).Select(Numeric).ToArray();
        var widths = Enumerable.Range(0, n).Select(i => Math.Max(Header[i].Length, Rows.Select(r => i < r.Length ? r[i].Length : 0).DefaultIfEmpty(0).Max())).ToArray();
        // Narrow the widest columns until the table fits.
        int Total() => widths.Sum() + (rules ? 3 * n + 1 : 2 * (n - 1));
        while (Total() > maxWidth && widths.Max() > 6) widths[Array.IndexOf(widths, widths.Max())]--;
        string Fit(string value, int i) { if (value.Length > widths[i]) value = value[..Math.Max(1, widths[i] - 1)] + "…"; return numeric[i] ? value.PadLeft(widths[i]) : value.PadRight(widths[i]); }
        string Line(string[] cells) => rules ? "│ " + string.Join(" │ ", Enumerable.Range(0, n).Select(i => Fit(i < cells.Length ? cells[i] : "", i))) + " │"
            : string.Join("  ", Enumerable.Range(0, n).Select(i => Fit(i < cells.Length ? cells[i] : "", i))).TrimEnd();
        string Rule(char left, char mid, char right) => left + string.Join(mid.ToString(), widths.Select(w => new string('─', w + 2))) + right;
        if (rules) yield return Rule('┌', '┬', '┐');
        yield return Line(Header);
        yield return rules ? Rule('├', '┼', '┤') : string.Join("  ", widths.Select(w => new string('─', w)));
        foreach (var row in Rows) yield return Line(row);
        if (rules) yield return Rule('└', '┴', '┘');
    }
}

/// <summary>Patterns over a reply's text. One that takes too long (or a computer that slept in the middle) finds nothing more
/// instead of stopping the reply from showing.</summary>
public static class RichText
{
    /// <summary>How long a pattern may look at one piece of a reply.</summary>
    public static readonly TimeSpan Time = TimeSpan.FromSeconds(1);
    public static IEnumerable<Match> Matches(Regex pattern, string text)
    {
        for (var match = First(pattern, text); match is { Success: true }; ) { yield return match; var last = match; match = Try(last.NextMatch); }
    }
    public static Match First(Regex pattern, string text) => Try(() => pattern.Match(text));
    static Match Try(Func<Match> find) { try { return find(); } catch (RegexMatchTimeoutException) { return Match.Empty; } }
}

public enum RichInlineKind { Plain, Bold, Italic, Code, Link }

/// <summary>One run of a line of Markdown text: plain, **bold**, *italic*, `code` or a [link](https://…).</summary>
public sealed record RichInlineSpan(RichInlineKind Kind, string Text, string? Url = null);

/// <summary>Inline Markdown as replies use it in paragraphs, lists and table cells.</summary>
public static class RichInline
{
    static readonly Regex Token = new(@"(\*\*(?!\s)[^*]+?\*\*|__(?!\s)[^_]+?__|`[^`]+`|\[[^\]]{1,1000}\]\(https?://[^\s)]+\)|(?<![\w*])\*(?![\s*])[^*\n]+?(?<!\s)\*(?![\w*])|(?<![\w_])_(?![\s_])[^_\n]+?(?<!\s)_(?![\w_]))", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public static IReadOnlyList<RichInlineSpan> Spans(string value)
    {
        var spans = new List<RichInlineSpan>();
        int offset = 0;
        foreach (Match match in RichText.Matches(Token, value))
        {
            if (match.Index > offset) spans.Add(new(RichInlineKind.Plain, value[offset..match.Index]));
            string token = match.Value;
            if (token.StartsWith("**", StringComparison.Ordinal) || token.StartsWith("__", StringComparison.Ordinal)) spans.Add(new(RichInlineKind.Bold, token[2..^2]));
            else if (token[0] == '`') spans.Add(new(RichInlineKind.Code, token[1..^1]));
            else if (token[0] == '[') { int end = token.IndexOf("](", StringComparison.Ordinal); spans.Add(new(RichInlineKind.Link, token[1..end], token[(end + 2)..^1])); }
            else spans.Add(new(RichInlineKind.Italic, token[1..^1]));
            offset = match.Index + match.Length;
        }
        if (offset < value.Length || spans.Count == 0) spans.Add(new(RichInlineKind.Plain, value[offset..]));
        return spans;
    }

    /// <summary>The text without its Markdown markers (links keep their words).</summary>
    public static string Plain(string value) => string.Concat(Spans(value).Select(s => s.Text));
}

/// <summary>How a reply table shares the card's width between its columns.</summary>
public static class RichTableLayout
{
    /// <summary>
    /// Column widths for <paramref name="room"/>: everything keeps its natural width when the table fits. Otherwise
    /// numbers keep theirs and text columns share the rest: one that needs less than an even share keeps its width,
    /// the long ones split what is left and wrap (never narrower than <paramref name="minText"/>).
    /// </summary>
    public static double[] Widths(double[] natural, bool[] numeric, double room, double minWidth = 72, double minText = 140)
    {
        var widths = natural.Select(w => Math.Max(minWidth, Math.Ceiling(w))).ToArray();
        if (!double.IsFinite(room) || room <= 0 || widths.Sum() <= room) return widths;
        var text = Enumerable.Range(0, widths.Length).Where(c => !numeric[c]).OrderBy(c => widths[c]).ToList();
        double left = room - Enumerable.Range(0, widths.Length).Where(c => numeric[c]).Sum(c => widths[c]);
        while (text.Count > 0)
        {
            double share = left / text.Count;
            if (widths[text[0]] <= share) { left -= widths[text[0]]; text.RemoveAt(0); continue; }
            foreach (var c in text) widths[c] = Math.Max(Math.Min(widths[c], minText), Math.Floor(share));
            break;
        }
        return widths;
    }
}

public static class RichTables
{
    /// <summary>Reads a pipe table (header, a --- line, then rows). Throws <see cref="FormatException"/> when it is not one.</summary>
    public static RichTable Parse(string markdown)
    {
        var lines = markdown.Replace("\r", "").Split('\n').Where(l => l.Trim().Length > 0).ToArray();
        if (lines.Length < 2 || !IsRule(lines[1])) throw new FormatException("A table needs a header and a --- line.");
        static string[] Cells(string line)
        {
            var text = line.Trim();
            if (text.StartsWith('|')) text = text[1..];
            if (text.EndsWith('|') && !text.EndsWith("\\|")) text = text[..^1];
            var cells = new List<string>(); var cell = new StringBuilder();
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] == '|') { cell.Append('|'); i++; continue; }
                if (text[i] == '|') { cells.Add(cell.ToString().Trim()); cell.Clear(); continue; }
                cell.Append(text[i]);
            }
            cells.Add(cell.ToString().Trim());
            return cells.ToArray();
        }
        var header = Cells(lines[0]);
        if (header.Length > RichLimits.Columns) throw new FormatException($"it has more than {RichLimits.Columns} columns");
        var rows = lines.Skip(2).Select(Cells).Select(r => r.Length >= header.Length ? r[..header.Length] : [.. r, .. Enumerable.Repeat("", header.Length - r.Length)]).ToArray();
        return new(header, rows);
    }

    /// <summary>The line under a table's header: |---|:---:|, dashes in every column.</summary>
    public static bool IsRule(string line)
    {
        var text = line.Trim();
        if (text.StartsWith('|')) text = text[1..];
        if (text.EndsWith('|')) text = text[..^1];
        return text.Split('|').All(c => Dashes(c.Trim()));
    }
    static bool Dashes(string cell)
    {
        if (cell.StartsWith(':')) cell = cell[1..];
        if (cell.EndsWith(':')) cell = cell[..^1];
        return cell.Length >= 3 && cell.All(c => c == '-');
    }

    /// <summary>A line that starts like the one under a table's header: dashes, then a column line.</summary>
    public static bool StartsRule(string line)
    {
        var text = line.TrimStart();
        if (text.StartsWith('|')) text = text[1..];
        int end = text.IndexOf('|');
        return end > 0 && Dashes(text[..end].Trim());
    }

    /// <summary>A cell read as a number: "$19,836" → 19836, "41%" → 41, "1.2k" stays text. Null when it is not a number.</summary>
    public static double? Number(string cell)
    {
        var text = cell.Trim().Replace("**", "").Replace(",", "").Replace(" ", "").Replace(" ", "");
        if (text.Length == 0) return null;
        bool negative = text.StartsWith('-') || text.StartsWith('−') || (text.StartsWith('(') && text.EndsWith(')'));
        text = text.Trim('(', ')').TrimStart('-', '−', '+');
        text = text.TrimStart('$', '€', '£', '¥').TrimEnd('%', '€', '$');
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || !double.IsFinite(value)) return null;
        return negative ? -value : value;
    }

    /// <summary>"Chart it": a chart drawn from the table, bars for one number column, a line when the first column looks like dates.</summary>
    public static RichChart Chart(RichTable table, string? title = null)
    {
        int numbers = Enumerable.Range(0, table.Header.Length).FirstOrDefault(i => i > 0 && table.Numeric(i), -1);
        if (numbers < 0) throw new FormatException("This table has no column of numbers to chart.");
        if (table.Rows.Length > RichLimits.Points) throw new FormatException($"it has more than {RichLimits.Points} rows");
        var x = table.Rows.Select(r => r.Length > 0 ? r[0] : "").ToArray();
        bool dates = x.Length > 1 && x.All(LooksLikeDate);
        var series = Enumerable.Range(1, table.Header.Length - 1).Where(table.Numeric).Take(dates ? 4 : 1)
            .Select(i => new RichSeries(table.Header[i], table.Rows.Select(r => RichCharts.Drawable(i < r.Length ? RichTables.Number(r[i]) ?? 0 : 0, table.Header[i])).ToArray())).ToArray();
        string unit = table.Rows.Select(r => numbers < r.Length ? r[numbers].Trim() : "").FirstOrDefault(c => c.Length > 0) is { } sample ? sample.StartsWith('$') ? "$" : sample.EndsWith('%') ? "%" : "" : "";
        return new(dates ? "line" : "bar", title ?? table.Header[numbers] + " by " + table.Header[0].ToLowerInvariant(), x, series, unit);
    }

    /// <summary>The table's chart, or null when it has nothing to chart or more than a chart can hold.</summary>
    public static RichChart? TryChart(RichTable table) { try { return Chart(table); } catch (FormatException) { return null; } }

    static readonly string[] Months = ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"];
    public static bool LooksLikeDate(string cell)
    {
        var text = cell.Trim().ToLowerInvariant();
        if (text.Length == 0) return false;
        if (Months.Any(m => text.StartsWith(m, StringComparison.Ordinal)) && text.Length <= 12) return true;
        if (Regex.IsMatch(text, @"^(q[1-4]\s*)?(19|20)\d\d$|^(19|20)\d\d[-/](0?[1-9]|1[0-2])([-/]\d{1,2})?$|^\d{1,2}[-/]\d{1,2}[-/](19|20)?\d\d$|^(19|20)\d\d\s*q[1-4]$")) return true;
        return false;
    }
}

public sealed record RichSeries(string Name, double[] Values);

/// <summary>A ```chart block: {"kind":"bar|line|area|donut|number","title","x":[...],"series":[{"name","values":[...]}],"unit"}.</summary>
public sealed record RichChart(string Kind, string Title, string[] X, RichSeries[] Series, string Unit)
{
    public static readonly string[] Kinds = ["bar", "line", "area", "donut", "number"];
    public double Max => Series.SelectMany(s => s.Values).DefaultIfEmpty(0).Max();
    public double Min => Series.SelectMany(s => s.Values).DefaultIfEmpty(0).Min();
}

public static class RichCharts
{
    /// <summary>A number a chart can draw: finite, and within ±1e15.</summary>
    internal static double Drawable(double value, string series) =>
        double.IsFinite(value) && Math.Abs(value) <= RichLimits.Number ? value : throw new FormatException("series “" + series + "” has a number too big to draw");

    // A block's text can hold half of a character pair, which JSON hands over as an error of its own.
    static string Words(JsonElement text) { try { return Short(text.GetString()!); } catch (InvalidOperationException) { throw new FormatException("it has text that can't be read"); } }
    static string Name(JsonProperty field) { try { return field.Name; } catch (InvalidOperationException) { throw new FormatException("it has text that can't be read"); } }
    // Labels are drawn in 60 px; a huge one is cut long after what shows.
    static string Short(string text) => text.Length <= RichLimits.Label ? text : text[..(RichLimits.Label - 1)] + "…";

    /// <summary>Reads a chart block. Throws <see cref="FormatException"/> with a reason a person can act on.</summary>
    public static RichChart Parse(string json)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16, AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }); }
        catch (Exception e) when (e is JsonException or ArgumentException) { throw new FormatException("it isn't valid JSON"); }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Array || (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out _) && !root.TryGetProperty("series", out _))) return FromRows(root);
            if (root.ValueKind != JsonValueKind.Object) throw new FormatException("it isn't a JSON object");
            string Text(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? Words(v).Trim() : "";
            string kind = Text("kind").ToLowerInvariant(); if (kind.Length == 0) kind = Text("type").ToLowerInvariant();
            if (kind.Length == 0) kind = "bar";
            if (kind is "big number" or "bignumber" or "kpi") kind = "number";
            if (kind is "pie") kind = "donut";
            if (kind is "column" or "bars") kind = "bar";
            if (!RichChart.Kinds.Contains(kind)) throw new FormatException("“" + kind + "” isn't a kind it can draw; use bar, line, area, donut or number");
            if (!root.TryGetProperty("series", out var seriesJson) || seriesJson.ValueKind != JsonValueKind.Array || seriesJson.GetArrayLength() == 0) throw new FormatException("it has no series");
            if (seriesJson.GetArrayLength() > RichLimits.Series) throw new FormatException($"it has more than {RichLimits.Series} series");
            var x = root.TryGetProperty("x", out var xs) && xs.ValueKind == JsonValueKind.Array ? xs.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? Words(v) : Short(v.GetRawText())).ToArray() : [];
            if (x.Length > RichLimits.Points) throw new FormatException($"it has more than {RichLimits.Points} labels");
            var series = new List<RichSeries>();
            foreach (var item in seriesJson.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) throw new FormatException("each series needs a name and values");
                string name = item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? Words(n) : "Series " + (series.Count + 1);
                if (!item.TryGetProperty("values", out var values) || values.ValueKind != JsonValueKind.Array) throw new FormatException("series “" + name + "” has no values");
                if (kind != "number" && values.GetArrayLength() > RichLimits.Points) throw new FormatException($"series “{name}” has more than {RichLimits.Points} values");
                var numbers = new List<double>();
                foreach (var v in values.EnumerateArray())
                {
                    if (v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)) numbers.Add(Drawable(d, name));
                    else if (v.ValueKind == JsonValueKind.String && RichTables.Number(Words(v)) is { } parsed) numbers.Add(Drawable(parsed, name));
                    else throw new FormatException("series “" + name + "” has a value that isn't a number");
                }
                if (kind != "number" && x.Length > 0 && numbers.Count != x.Length) throw new FormatException($"series “{name}” has {numbers.Count} values for {x.Length} labels");
                series.Add(new(name, numbers.ToArray()));
            }
            if (series.All(s => s.Values.Length == 0) || kind is "number" or "donut" && series[0].Values.Length == 0) throw new FormatException("it has no values");
            if (x.Length == 0 && kind != "number") x = Enumerable.Range(1, series.Max(s => s.Values.Length)).Select(i => i.ToString(CultureInfo.InvariantCulture)).ToArray();
            if (kind == "donut") Donut(series[0]);
            string title = Text("title"); if (title.Length == 0) title = series.Count == 1 ? series[0].Name : "Chart";
            return new(kind, title, x, series.ToArray(), Text("unit"));
        }
    }

    static void Donut(RichSeries series)
    {
        if (series.Values.Any(v => v < 0)) throw new FormatException("a donut can't show negative values");
        if (series.Values.Sum() <= 0) throw new FormatException("a donut needs a value above zero");
    }

    /// <summary>The older chart block (rows of objects with "x" and "y" names) is still drawn.</summary>
    static RichChart FromRows(JsonElement root)
    {
        var rows = root.ValueKind == JsonValueKind.Array ? root : root.GetProperty("data");
        if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() == 0) throw new FormatException("it has no rows");
        if (rows.GetArrayLength() > RichLimits.Points) throw new FormatException($"it has more than {RichLimits.Points} rows");
        if (rows.EnumerateArray().Any(r => r.ValueKind != JsonValueKind.Object)) throw new FormatException("use an array of row objects");
        string Text(string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? Words(v) : "";
        var first = rows[0];
        var names = first.EnumerateObject().Select(Name).ToArray();
        if (names.Length == 0) throw new FormatException("it has no column of numbers");
        string xName = Text("x") is { Length: > 0 } given ? given : names.FirstOrDefault(n => first.GetProperty(n).ValueKind == JsonValueKind.String) ?? names[0];
        string[] yNames = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("y", out var y) && y.ValueKind == JsonValueKind.Array ? y.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? Words(v) : throw new FormatException("“y” names the columns to draw")).ToArray()
            : names.Where(n => n != xName && first.GetProperty(n).ValueKind == JsonValueKind.Number).ToArray();
        if (yNames.Length == 0 || !rows.EnumerateArray().Any(r => yNames.Any(n => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number))) throw new FormatException("it has no column of numbers");
        if (yNames.Length > RichLimits.Series) throw new FormatException($"it has more than {RichLimits.Series} series");
        var x = rows.EnumerateArray().Select(r => r.TryGetProperty(xName, out var v) ? v.ValueKind == JsonValueKind.String ? Words(v) : Short(v.GetRawText()) : "").ToArray();
        var series = yNames.Select(n => new RichSeries(Short(n), rows.EnumerateArray().Select(r => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? Drawable(v.GetDouble(), n) : 0).ToArray())).ToArray();
        string kind = Text("type").ToLowerInvariant() switch { "line" => "line", "area" => "area", "donut" or "pie" => "donut", _ => "bar" };
        if (kind == "donut") Donut(series[0]);
        return new(kind, Text("title") is { Length: > 0 } t ? t : "Chart", x, series, "");
    }

    public static bool TryParse(string json, out RichChart? chart, out string reason)
    {
        try { chart = Parse(json); reason = ""; return true; }
        catch (FormatException e) { chart = null; reason = e.Message; return false; }
    }

    /// <summary>The block as JSON again, after Chart it or a kind switch.</summary>
    public static string Json(RichChart chart) => JsonSerializer.Serialize(new { kind = chart.Kind, title = chart.Title, x = chart.X, series = chart.Series.Select(s => new { name = s.Name, values = s.Values }), unit = chart.Unit });

    /// <summary>An axis value in the chart's unit: 6000 with "$" → "$6k", 41 with "%" → "41%".</summary>
    public static string Label(double value, string unit)
    {
        string number = Math.Abs(value) >= 1_000_000 ? (value / 1_000_000).ToString("0.#", CultureInfo.InvariantCulture) + "M"
            : Math.Abs(value) >= 1_000 ? (value / 1_000).ToString("0.#", CultureInfo.InvariantCulture) + "k"
            : value.ToString(Math.Abs(value) < 10 && value != Math.Round(value) ? "0.##" : "0", CultureInfo.InvariantCulture);
        return unit switch { "$" or "€" or "£" => unit + number, "" => number, "%" => number + "%", _ => number + " " + unit };
    }

    /// <summary>Round steps for the value axis: 0, 2k, 4k, 6k for a maximum of 5.9k.</summary>
    public static double[] Ticks(double max, int count = 3)
    {
        if (max <= 0) return [0];
        double rough = max / count, power = Math.Pow(10, Math.Floor(Math.Log10(rough)));
        double step = new[] { 1, 2, 2.5, 5, 10 }.Select(m => m * power).FirstOrDefault(s => s >= rough);
        if (step <= 0) return [0]; // a value too small to have steps
        var ticks = new List<double>();
        for (double v = 0; v < max + step * 0.999 && ticks.Count < 12; v += step) ticks.Add(Math.Round(v, 10));
        return ticks.ToArray();
    }

    public static string Slug(string title)
    {
        var slug = Regex.Replace(title.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        if (slug.Length > 60) slug = slug[..60].TrimEnd('-');
        return slug.Length == 0 ? "chart" : slug;
    }

    static readonly string[] Palette = ["#C9683F", "#2E5E9E", "#2F7A45", "#8A4FB0", "#B4372B", "#8A837A"];
    static string X(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);
    static string Escape(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");

    /// <summary>The chart as SVG, for Save and for mason (which does not draw charts in the terminal).</summary>
    public static string Svg(RichChart chart, int width = 720, int height = 300)
    {
        var svg = new StringBuilder();
        svg.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{width}\" height=\"{height}\" viewBox=\"0 0 {width} {height}\" font-family=\"Segoe UI, Inter, sans-serif\">");
        svg.Append($"<title>{Escape(chart.Title)}</title><rect width=\"{width}\" height=\"{height}\" fill=\"#FFFFFF\"/>");
        if (chart.Kind == "number")
        {
            var value = chart.Series[0].Values.LastOrDefault();
            svg.Append($"<text x=\"{width / 2}\" y=\"{height / 2}\" font-size=\"48\" font-weight=\"600\" text-anchor=\"middle\" fill=\"#1F1D1A\">{Escape(Label(value, chart.Unit))}</text>");
            svg.Append($"<text x=\"{width / 2}\" y=\"{height / 2 + 32}\" font-size=\"14\" text-anchor=\"middle\" fill=\"#8A837A\">{Escape(chart.Series[0].Name)}</text></svg>");
            return svg.ToString();
        }
        if (chart.Kind == "donut")
        {
            double total = chart.Series[0].Values.Sum(), angle = -Math.PI / 2; double cx = height / 2.0, cy = height / 2.0, r = height * .38, inner = r * .58;
            for (int i = 0; i < chart.X.Length && i < chart.Series[0].Values.Length; i++)
            {
                double sweep = total <= 0 ? 0 : chart.Series[0].Values[i] / total * Math.PI * 2; if (sweep <= 0) continue;
                double a2 = angle + Math.Min(sweep, Math.PI * 2 - 0.0001); int large = sweep > Math.PI ? 1 : 0;
                string P(double a, double radius) => X(cx + radius * Math.Cos(a)) + " " + X(cy + radius * Math.Sin(a));
                svg.Append($"<path d=\"M{P(angle, r)} A{X(r)} {X(r)} 0 {large} 1 {P(a2, r)} L{P(a2, inner)} A{X(inner)} {X(inner)} 0 {large} 0 {P(angle, inner)}Z\" fill=\"{Palette[i % Palette.Length]}\"/>");
                svg.Append($"<rect x=\"{X(height + 10)}\" y=\"{X(30 + i * 22)}\" width=\"10\" height=\"10\" rx=\"2\" fill=\"{Palette[i % Palette.Length]}\"/><text x=\"{X(height + 26)}\" y=\"{X(39 + i * 22)}\" font-size=\"12\" fill=\"#1F1D1A\">{Escape(chart.X[i])} · {Escape(Label(chart.Series[0].Values[i], chart.Unit))}</text>");
                angle = a2;
            }
            return svg.Append("</svg>").ToString();
        }
        double left = 44, right = width - 14, top = 20, bottom = height - 26;
        var ticks = Ticks(Math.Max(chart.Max, 0));
        double max = ticks[^1] <= 0 ? 1 : ticks[^1];
        double Y(double v) => bottom - (bottom - top) * Math.Max(0, v) / max;
        foreach (var tick in ticks)
        {
            svg.Append($"<line x1=\"{X(left)}\" y1=\"{X(Y(tick))}\" x2=\"{X(right)}\" y2=\"{X(Y(tick))}\" stroke=\"#F0ECE6\"/>");
            svg.Append($"<text x=\"4\" y=\"{X(Y(tick) + 4)}\" font-size=\"10\" fill=\"#8A837A\">{Escape(Label(tick, chart.Unit))}</text>");
        }
        int n = chart.X.Length; double slot = n == 0 ? 0 : (right - left) / n;
        for (int i = 0; i < n; i++) svg.Append($"<text x=\"{X(left + slot * (i + .5))}\" y=\"{X(height - 10)}\" font-size=\"10\" text-anchor=\"middle\" fill=\"#8A837A\">{Escape(chart.X[i])}</text>");
        for (int s = 0; s < chart.Series.Length; s++)
        {
            var values = chart.Series[s].Values; string color = Palette[s % Palette.Length];
            if (chart.Kind == "bar")
            {
                double group = slot * .66, bar = group / chart.Series.Length;
                for (int i = 0; i < n && i < values.Length; i++)
                    svg.Append($"<rect x=\"{X(left + slot * i + (slot - group) / 2 + bar * s)}\" y=\"{X(Y(values[i]))}\" width=\"{X(Math.Max(1, bar - 2))}\" height=\"{X(bottom - Y(values[i]))}\" rx=\"3\" fill=\"{color}\"/>");
            }
            else
            {
                var points = string.Join(" ", Enumerable.Range(0, Math.Min(n, values.Length)).Select(i => X(left + slot * (i + .5)) + "," + X(Y(values[i]))));
                if (chart.Kind == "area" && values.Length > 0) svg.Append($"<polygon points=\"{X(left + slot * .5)},{X(bottom)} {points} {X(left + slot * (Math.Min(n, values.Length) - .5))},{X(bottom)}\" fill=\"{color}\" fill-opacity=\".18\"/>");
                svg.Append($"<polyline points=\"{points}\" fill=\"none\" stroke=\"{color}\" stroke-width=\"2\"/>");
            }
        }
        return svg.Append("</svg>").ToString();
    }
}

/// <summary>What a code block's opening line (and the line before it) say about it: the language, and the project file
/// and lines it came from, from ```js path=src/checkout.js:18-22 or a path on the line before.</summary>
public sealed record RichFence(string Language, string? Path, int? From, int? To)
{
    /// <summary>"src/checkout.js · lines 18–22", or the language, or "Code".</summary>
    public string Label => Path != null ? Path + (From is { } a ? To is { } b && b != a ? $" · lines {a}–{b}" : $" · line {a}" : "") : Language.Length > 0 ? Language : "Code";

    static readonly Regex PathToken = new(@"(?<path>(?:[\w.-]+[/\\])*[\w.-]+\.[A-Za-z][\w]{0,7})(?::(?<a>\d+)(?:[-–](?<b>\d+))?)?", RegexOptions.CultureInvariant);

    // A number too long for a line number (a time in a log's name) leaves the file without one.
    static int? Line(Group digits) => digits.Success && int.TryParse(digits.Value, NumberStyles.None, CultureInfo.InvariantCulture, out int line) ? line : null;

    public static RichFence Parse(string info, string? lineBefore = null)
    {
        info = info.Trim();
        if (info.Length > 400) info = info[..400]; // a language, a path and lines are never this long
        string language = info.Split([' ', '\t', '{'], 2)[0];
        string? path = null; int? from = null, to = null;
        // ```js path=src/checkout.js:18-22, ```js title="src/a.js", ```src/a.js:3, ```js:src/a.js
        var attribute = Regex.Match(info, @"(?:path|file|title)\s*=\s*""?(?<value>[^""\s]+)""?", RegexOptions.IgnoreCase);
        string? candidate = attribute.Success ? attribute.Groups["value"].Value : null;
        if (candidate == null && language.Contains(':') && !language.Contains("://")) { var parts = language.Split(':', 2); if (parts[1].Contains('.') || parts[1].Contains('/')) { candidate = parts[1]; language = parts[0]; } }
        if (candidate == null && (language.Contains('/') || Regex.IsMatch(language, @"\.[A-Za-z]{1,6}(:\d+(-\d+)?)?$"))) { candidate = language; language = Extension(language); }
        if (candidate != null && PathToken.Match(candidate) is { Success: true } m)
        {
            path = m.Groups["path"].Value.Replace('\\', '/');
            from = Line(m.Groups["a"]);
            if (from != null) to = Line(m.Groups["b"]);
        }
        // A short line just before the block that names one file: "In `src/checkout.js` (lines 18–22):".
        if (path == null && lineBefore is { } before && before.Trim().Length is > 0 and < 160 && before.TrimEnd().EndsWith(':'))
        {
            var named = PathToken.Matches(before).Where(t => t.Groups["path"].Value.Contains('/') || t.Groups["path"].Value.Contains('.')).Where(t => !Regex.IsMatch(t.Groups["path"].Value, @"^\d+(\.\d+)+$")).ToArray();
            if (named.Length == 1)
            {
                path = named[0].Groups["path"].Value.Replace('\\', '/');
                from = Line(named[0].Groups["a"]);
                if (from != null) to = Line(named[0].Groups["b"]);
                var lines = Regex.Match(before, @"lines?\s+(?<a>\d+)(?:\s*[-–]\s*(?<b>\d+))?", RegexOptions.IgnoreCase);
                if (lines.Success && from == null) { from = Line(lines.Groups["a"]); if (from != null) to = Line(lines.Groups["b"]); }
            }
        }
        if (language.Length == 0 && path != null) language = Extension(path);
        return new(language.ToLowerInvariant(), path, from, to);
    }

    static string Extension(string path) => System.IO.Path.GetExtension(path.Split(':')[0]).TrimStart('.').ToLowerInvariant() switch
    {
        "js" or "mjs" or "cjs" or "jsx" => "js", "ts" or "tsx" => "ts", "py" => "python", "cs" => "csharp", "rb" => "ruby", "rs" => "rust", "sh" => "bash", "ps1" => "powershell",
        "" => "", var other => other
    };
}

/// <summary>The colour of each part of a line of code: keywords, strings, numbers, comments and function names.</summary>
public enum RichTokenKind { Plain, Keyword, String, Number, Comment, Function }
public sealed record RichToken(RichTokenKind Kind, string Text);

public static class RichCode
{
    static readonly Dictionary<string, string[]> Keywords = new()
    {
        ["js"] = ["export", "import", "from", "async", "await", "function", "return", "const", "let", "var", "if", "else", "for", "while", "of", "in", "new", "class", "extends", "this", "true", "false", "null", "undefined", "try", "catch", "throw", "typeof", "default", "switch", "case", "break", "continue", "interface", "type", "enum", "public", "private", "readonly"],
        ["python"] = ["def", "class", "return", "import", "from", "as", "if", "elif", "else", "for", "while", "in", "not", "and", "or", "is", "with", "try", "except", "finally", "raise", "yield", "lambda", "pass", "True", "False", "None", "async", "await", "self"],
        ["csharp"] = ["using", "namespace", "public", "private", "protected", "internal", "static", "sealed", "class", "record", "struct", "interface", "enum", "void", "var", "new", "return", "if", "else", "for", "foreach", "while", "in", "async", "await", "true", "false", "null", "string", "int", "bool", "double", "this", "const", "readonly", "throw", "try", "catch", "switch", "case", "is", "not"],
        ["bash"] = ["if", "then", "else", "fi", "for", "do", "done", "while", "case", "esac", "function", "export", "local", "return", "echo", "cd"],
        ["css"] = ["important"],
        ["sql"] = ["select", "from", "where", "join", "left", "right", "inner", "on", "group", "by", "order", "insert", "into", "values", "update", "set", "delete", "create", "table", "as", "and", "or", "not", "null", "limit"],
        ["json"] = ["true", "false", "null"],
        ["html"] = [],
    };

    static string Family(string language) => language switch
    {
        "js" or "javascript" or "ts" or "typescript" or "jsx" or "tsx" or "java" or "kotlin" or "swift" or "go" or "rust" or "c" or "cpp" or "c++" => "js",
        "py" or "python" => "python", "cs" or "csharp" or "c#" => "csharp", "sh" or "bash" or "zsh" or "shell" or "powershell" or "ps1" => "bash",
        "css" or "scss" => "css", "sql" => "sql", "json" => "json", "html" or "xml" or "svg" => "html", _ => "js"
    };

    /// <summary>Splits one block into coloured parts. The language decides the keywords and the comment marks.</summary>
    public static IReadOnlyList<RichToken> Tokens(string code, string language)
    {
        var family = Family(language.ToLowerInvariant());
        var words = new HashSet<string>(Keywords[family], family == "sql" ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        string comment = family switch { "python" or "bash" => @"#[^\n]*", "html" => @"<!--[\s\S]*?-->", "css" => @"/\*[\s\S]*?\*/", "sql" => @"--[^\n]*", _ => @"//[^\n]*|/\*[\s\S]*?\*/" };
        var pattern = new Regex($@"(?<comment>{comment})|(?<string>""(?:\\.|[^""\\\n])*""|'(?:\\.|[^'\\\n])*'|`(?:\\.|[^`\\])*`)|(?<number>\b\d+(?:\.\d+)?\b)|(?<word>[A-Za-z_$][\w$]*)(?<call>\s*\()?", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        var tokens = new List<RichToken>(); int at = 0;
        foreach (Match m in RichText.Matches(pattern, code))
        {
            if (m.Index > at) tokens.Add(new(RichTokenKind.Plain, code[at..m.Index]));
            if (m.Groups["comment"].Success) tokens.Add(new(RichTokenKind.Comment, m.Value));
            else if (m.Groups["string"].Success) tokens.Add(new(RichTokenKind.String, m.Value));
            else if (m.Groups["number"].Success) tokens.Add(new(RichTokenKind.Number, m.Value));
            else
            {
                var word = m.Groups["word"].Value;
                var kind = words.Contains(word) ? RichTokenKind.Keyword : m.Groups["call"].Success && family != "html" ? RichTokenKind.Function : RichTokenKind.Plain;
                tokens.Add(new(kind, word));
                if (m.Groups["call"].Success) tokens.Add(new(RichTokenKind.Plain, m.Groups["call"].Value));
            }
            at = m.Index + m.Length;
        }
        if (at < code.Length) tokens.Add(new(RichTokenKind.Plain, code[at..]));
        // Neighbouring plain parts are joined, so a renderer makes fewer runs.
        var joined = new List<RichToken>(); var plain = new StringBuilder();
        void Flush() { if (plain.Length > 0) joined.Add(new(RichTokenKind.Plain, plain.ToString())); plain.Clear(); }
        foreach (var token in tokens)
            if (token.Kind == RichTokenKind.Plain) plain.Append(token.Text);
            else { Flush(); joined.Add(token); }
        Flush();
        return joined;
    }
}

/// <summary>A ```mermaid flowchart or sequence diagram, as boxes, arrows and labels to draw natively.</summary>
public sealed record DiagramNode(string Id, string Label, string Shape);
public sealed record DiagramEdge(string From, string To, string Label, bool Dashed, bool Arrow);
public sealed record Diagram(string Kind, string Direction, DiagramNode[] Nodes, DiagramEdge[] Edges);

public sealed record DiagramBox(string Id, string Label, string Shape, double X, double Y, double Width, double Height);
public sealed record DiagramLine(double[] Points, string Label, double LabelX, double LabelY, bool Dashed, bool Arrow);
public sealed record DiagramLayout(double Width, double Height, DiagramBox[] Boxes, DiagramLine[] Lines, DiagramLine[] Lifelines);

public static class Mermaid
{
    public const string Unsupported = "This kind of diagram isn't drawn yet";

    /// <summary>Reads a flowchart/graph (LR, RL, TD, TB, BT) or a sequenceDiagram. Other kinds throw <see cref="NotSupportedException"/>;
    /// a flowchart that names nothing, or a diagram past <see cref="RichLimits"/>, throws <see cref="FormatException"/>.</summary>
    public static Diagram Parse(string source)
    {
        try { return Read(source); }
        catch (RegexMatchTimeoutException) { throw TooBig(); }
    }
    static Diagram Read(string source)
    {
        if (source.Length > RichLimits.Source) throw TooBig();
        var lines = source.Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("%%", StringComparison.Ordinal)).ToList();
        if (lines.Count == 0) throw new FormatException("the diagram is empty");
        if (lines.Any(l => l.Length > RichLimits.Line)) throw TooBig();
        var head = lines[0].Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        if (head[0] is "flowchart" or "graph")
        {
            string direction = head.Length > 1 ? head[1].Trim().TrimEnd(';').ToUpperInvariant() : "TD";
            if (direction == "TB") direction = "TD";
            if (direction is not ("LR" or "RL" or "TD" or "BT")) direction = "TD";
            return Flowchart(direction, lines.Skip(1).SelectMany(l => l.Split(';')).Select(l => l.Trim()).Where(l => l.Length > 0));
        }
        if (head[0] == "sequenceDiagram") return Sequence(lines.Skip(1));
        throw new NotSupportedException(Unsupported);
    }

    // Spaces can be split between the parts of these patterns in very many ways; a line that needs longer than this isn't a diagram's.
    static readonly TimeSpan Time = TimeSpan.FromMilliseconds(250);
    static FormatException TooBig() => new("it is too big to draw");
    static string Label(string text) => text.Length <= RichLimits.Label ? text : throw new FormatException("a label is too long to draw");

    static readonly Regex NodeId = new(@"^(?<id>[\p{L}\p{N}_](?:[\p{L}\p{N}_.]|-(?=[\p{L}\p{N}_]))*)\s*", RegexOptions.CultureInvariant, Time);
    /// <summary>The brackets a box's label can stand in, the longer ones first, and the shape each draws.</summary>
    static readonly (string Open, string Close, string Shape)[] Brackets = [("[[", "]]", "box"), ("[(", ")]", "box"), ("((", "))", "circle"), ("([", "])", "round"), ("[", "]", "box"), ("(", ")", "round"), ("{{", "}}", "diamond"), ("{", "}", "diamond"), (">", "]", "box")];

    /// <summary>A box as a statement names it: its id, its label when it has one, its shape, and how much of the text that took.</summary>
    sealed record NodeRef(string Id, string? Label, string Shape, int Length)
    {
        public static NodeRef? Match(string text)
        {
            var id = NodeId.Match(text);
            if (!id.Success) return null;
            foreach (var (open, close, shape) in Brackets)
            {
                if (string.CompareOrdinal(text, id.Length, open, 0, open.Length) != 0) continue;
                int start = id.Length + open.Length, end = Quoted(text, start, close);
                if (end < 0) end = End(text, start, open, close);
                if (end < 0) continue;
                string label = text[start..end].Trim().Trim('"').Replace("<br>", " ").Replace("<br/>", " ");
                return new(id.Groups["id"].Value, Mermaid.Label(label), shape, end + close.Length);
            }
            return new(id.Groups["id"].Value, null, "box", id.Length);
        }

        /// <summary>Where a label in quotes ends, which may hold any bracket: A["() => load"]. -1 when it isn't in quotes.</summary>
        static int Quoted(string text, int start, string close)
        {
            while (start < text.Length && text[start] == ' ') start++;
            if (start >= text.Length || text[start] != '"') return -1;
            int end = text.IndexOf('"', start + 1);
            if (end < 0) return -1;
            for (end++; end < text.Length && text[end] == ' '; ) end++;
            return string.CompareOrdinal(text, end, close, 0, close.Length) == 0 ? end : -1;
        }

        /// <summary>Where a label ends: at the bracket that closes it, past brackets of its own as in A(() => load); without one, at the first.</summary>
        static int End(string text, int start, string open, string close)
        {
            char up = close[0] switch { ']' => '[', ')' => '(', _ => '{' }, down = close[0];
            int first = text.IndexOf(close, start, StringComparison.Ordinal), depth = 0;
            for (int i = start; first >= 0 && i < text.Length; i++)
            {
                if (depth <= 0 && string.CompareOrdinal(text, i, close, 0, close.Length) == 0) return i;
                if (text[i] == up) depth++; else if (text[i] == down) depth--;
            }
            return first;
        }
    }

    static readonly Regex Link = new(@"^\s*(?:(?<a>--\s*(?<text>[^->|][^>]*?)\s*-->)|(?<a>-\.\s*(?<text>[^.>|][^>]*?)\s*\.->)|(?<a>==\s*(?<text>[^=>|][^>]*?)\s*==>)|(?<a><-->|-->|---|-\.->|-\.-|==>|===|--x|--o|~~~))\s*(?:\|(?<pipe>[^|]*)\|)?\s*", RegexOptions.CultureInvariant, Time);

    static Diagram Flowchart(string direction, IEnumerable<string> statements)
    {
        var nodes = new List<DiagramNode>(); var edges = new List<DiagramEdge>();
        DiagramNode Node(NodeRef found)
        {
            int at = nodes.FindIndex(n => n.Id == found.Id);
            if (at < 0)
            {
                if (nodes.Count == RichLimits.Boxes) throw new FormatException($"it has more than {RichLimits.Boxes} boxes");
                nodes.Add(new(Label(found.Id), found.Label ?? found.Id, found.Shape)); return nodes[^1];
            }
            if (found.Label != null) nodes[at] = nodes[at] with { Label = found.Label, Shape = found.Shape };
            return nodes[at];
        }
        foreach (var statement in statements)
        {
            var first = statement.Split(' ', 2)[0];
            if (first is "subgraph" or "end" or "direction" or "classDef" or "class" or "style" or "linkStyle" or "click") continue;
            string rest = statement; DiagramNode? previous = null; string? pendingLabel = null; bool pendingDashed = false, pendingArrow = true;
            while (rest.Length > 0)
            {
                if (NodeRef.Match(rest) is not { } node) break;
                // A & B --> C: the first of the group is enough for layout.
                var current = Node(node);
                if (previous != null)
                {
                    if (edges.Count == RichLimits.Arrows) throw new FormatException($"it has more than {RichLimits.Arrows} arrows");
                    edges.Add(new(previous.Id, current.Id, Label(pendingLabel ?? ""), pendingDashed, pendingArrow));
                }
                rest = rest[node.Length..].TrimStart();
                while (rest.StartsWith('&') && NodeRef.Match(rest[1..].TrimStart()) is { } other) { Node(other); rest = rest[1..].TrimStart()[other.Length..].TrimStart(); }
                var link = Link.Match(rest);
                if (!link.Success || link.Length == 0) break;
                string arrow = link.Groups["a"].Value;
                pendingLabel = (link.Groups["pipe"].Success ? link.Groups["pipe"].Value : link.Groups["text"].Success ? link.Groups["text"].Value : "").Trim().Trim('"');
                pendingDashed = arrow.Contains('.'); pendingArrow = arrow.EndsWith('>') || arrow.EndsWith('x') || arrow.EndsWith('o');
                previous = current; rest = rest[link.Length..];
            }
        }
        if (nodes.Count == 0) throw new FormatException("it names no boxes");
        return new("flowchart", direction, nodes.ToArray(), edges.ToArray());
    }

    static readonly Regex Message = new(@"^(?<from>[^-<>:+]+?)\s*(?<arrow>-->>|->>|-->|->|--x|-x|--\)|-\))\s*[+-]?(?<to>[^:]+?)\s*:\s*(?<text>.*)$", RegexOptions.CultureInvariant, Time);
    static readonly Regex Participant = new(@"^(participant|actor)\s+(?<id>.+?)(?:\s+as\s+(?<label>.+))?$", RegexOptions.CultureInvariant, Time);

    static Diagram Sequence(IEnumerable<string> lines)
    {
        var nodes = new List<DiagramNode>(); var edges = new List<DiagramEdge>();
        void Add(string id, string? label = null) { id = Label(id.Trim()); if (nodes.All(n => n.Id != id)) nodes.Add(new(id, Label(label ?? id), "box")); else if (label != null) { int at = nodes.FindIndex(n => n.Id == id); nodes[at] = nodes[at] with { Label = Label(label) }; } }
        foreach (var line in lines)
        {
            var participant = Participant.Match(line);
            if (participant.Success) { Add(participant.Groups["id"].Value, participant.Groups["label"].Success ? participant.Groups["label"].Value.Trim() : null); continue; }
            var message = Message.Match(line);
            if (!message.Success) continue;
            Add(message.Groups["from"].Value); Add(message.Groups["to"].Value);
            edges.Add(new(message.Groups["from"].Value.Trim(), message.Groups["to"].Value.Trim(), Label(message.Groups["text"].Value.Trim()), message.Groups["arrow"].Value.StartsWith("--", StringComparison.Ordinal), true));
            if (nodes.Count > RichLimits.Participants || edges.Count > RichLimits.Messages) throw TooBig();
        }
        if (nodes.Count == 0) throw new FormatException("it names no participants");
        if (nodes.Count > RichLimits.Participants) throw TooBig();
        return new("sequence", "LR", nodes.ToArray(), edges.ToArray());
    }

    /// <summary>Width of a label in the 12 px monospace node font.</summary>
    public static double TextWidth(string text, double size = 12) => text.Length * size * 0.6;

    /// <summary>Places the boxes and routes the arrows. Flowcharts go in ranks along the direction; a link back to an
    /// earlier rank goes round, under (or beside) the boxes.</summary>
    public static DiagramLayout Layout(Diagram diagram)
    {
        if (diagram.Kind == "sequence") return SequenceLayout(diagram);
        var ids = diagram.Nodes.Select(n => n.Id).ToList();
        var outgoing = ids.ToDictionary(i => i, _ => new List<string>());
        foreach (var e in diagram.Edges) if (outgoing.ContainsKey(e.From) && outgoing.ContainsKey(e.To)) outgoing[e.From].Add(e.To);
        // Back edges by depth-first search from each node in order of appearance.
        var state = ids.ToDictionary(i => i, _ => 0); var back = new HashSet<(string, string)>();
        void Visit(string id) { state[id] = 1; foreach (var to in outgoing[id]) { if (state[to] == 1) back.Add((id, to)); else if (state[to] == 0) Visit(to); } state[id] = 2; }
        foreach (var id in ids) if (state[id] == 0) Visit(id);
        var rank = ids.ToDictionary(i => i, _ => 0);
        for (int pass = 0; pass < ids.Count; pass++)
        {
            bool changed = false;
            foreach (var e in diagram.Edges) if (rank.ContainsKey(e.From) && rank.ContainsKey(e.To) && !back.Contains((e.From, e.To)) && e.From != e.To && rank[e.To] < rank[e.From] + 1) { rank[e.To] = rank[e.From] + 1; changed = true; }
            if (!changed) break;
        }
        bool horizontal = diagram.Direction is "LR" or "RL";
        const double margin = 24, nodeHeight = 40, crossGap = 28;
        var size = diagram.Nodes.ToDictionary(n => n.Id, n => (W: Math.Max(n.Shape == "circle" ? 60 : 96, TextWidth(n.Label) + 36), H: n.Shape == "diamond" ? 52 : nodeHeight));
        int ranks = rank.Values.Max() + 1;
        var byRank = Enumerable.Range(0, ranks).Select(r => ids.Where(i => rank[i] == r).ToList()).ToList();
        // Space along the flow: the longest edge label between two ranks decides the gap.
        double Gap(int r) => Math.Max(horizontal ? 90 : 46, diagram.Edges.Where(e => rank.GetValueOrDefault(e.From) == r && !back.Contains((e.From, e.To))).Select(e => TextWidth(e.Label, 11) * (horizontal ? 1 : 0) + 30).DefaultIfEmpty(0).Max());
        var along = new double[ranks]; var rankSize = new double[ranks];
        for (int r = 0; r < ranks; r++) rankSize[r] = byRank[r].Select(i => horizontal ? size[i].W : size[i].H).DefaultIfEmpty(0).Max();
        double cursor = margin;
        for (int r = 0; r < ranks; r++) { along[r] = cursor; cursor += rankSize[r] + (r < ranks - 1 ? Gap(r) : 0); }
        double alongTotal = cursor + margin;
        double Cross(string i) => horizontal ? size[i].H : size[i].W;
        double crossMax = byRank.Select(list => list.Sum(Cross) + crossGap * Math.Max(0, list.Count - 1)).DefaultIfEmpty(0).Max();
        var boxes = new Dictionary<string, DiagramBox>();
        for (int r = 0; r < ranks; r++)
        {
            var list = byRank[r]; double total = list.Sum(Cross) + crossGap * Math.Max(0, list.Count - 1);
            double c = margin + (crossMax - total) / 2;
            foreach (var id in list)
            {
                var node = diagram.Nodes.First(n => n.Id == id);
                double a = along[r] + (rankSize[r] - (horizontal ? size[id].W : size[id].H)) / 2;
                double x = horizontal ? a : c, y = horizontal ? c : a;
                if (diagram.Direction == "RL") x = alongTotal - x - size[id].W;
                if (diagram.Direction == "BT") y = alongTotal - y - size[id].H;
                boxes[id] = new(id, node.Label, node.Shape, x, y, size[id].W, size[id].H);
                c += Cross(id) + crossGap;
            }
        }
        double width = horizontal ? alongTotal : crossMax + 2 * margin, height = horizontal ? crossMax + 2 * margin : alongTotal;
        var lines = new List<DiagramLine>(); int backCount = 0;
        foreach (var e in diagram.Edges)
        {
            if (!boxes.TryGetValue(e.From, out var a) || !boxes.TryGetValue(e.To, out var b)) continue;
            if (!back.Contains((e.From, e.To)) && e.From != e.To)
            {
                double[] points;
                if (horizontal)
                {
                    bool rightward = b.X >= a.X;
                    double x1 = rightward ? a.X + a.Width : a.X, y1 = a.Y + a.Height / 2, x2 = rightward ? b.X : b.X + b.Width, y2 = b.Y + b.Height / 2;
                    double mid = (x1 + x2) / 2;
                    points = Math.Abs(y1 - y2) < 1 ? [x1, y1, x2, y2] : [x1, y1, mid, y1, mid, y2, x2, y2];
                    // A bent edge labels its own last run, so two edges leaving one box never stack their labels.
                    bool straight = Math.Abs(y1 - y2) < 1;
                    lines.Add(new(points, e.Label, straight ? (x1 + x2) / 2 : (mid + x2) / 2, (straight ? y1 : y2) - 8, e.Dashed, e.Arrow));
                }
                else
                {
                    bool downward = b.Y >= a.Y;
                    double x1 = a.X + a.Width / 2, y1 = downward ? a.Y + a.Height : a.Y, x2 = b.X + b.Width / 2, y2 = downward ? b.Y : b.Y + b.Height;
                    double mid = (y1 + y2) / 2;
                    points = Math.Abs(x1 - x2) < 1 ? [x1, y1, x2, y2] : [x1, y1, x1, mid, x2, mid, x2, y2];
                    lines.Add(new(points, e.Label, Math.Abs(x1 - x2) < 1 ? x1 + 10 + TextWidth(e.Label, 11) / 2 : (x1 + x2) / 2, Math.Abs(x1 - x2) < 1 ? (y1 + y2) / 2 + 4 : mid - 6, e.Dashed, e.Arrow));
                }
            }
            else
            {
                // Round the boxes: under them for a left-to-right chart, to the right of them for a top-down one.
                backCount++;
                if (horizontal)
                {
                    double below = boxes.Values.Max(x => x.Y + x.Height) + 22 * backCount;
                    double x1 = a.X + a.Width / 2, x2 = b.X + b.Width / 2;
                    lines.Add(new([x1, a.Y + a.Height, x1, below, x2, below, x2, b.Y + b.Height + 4], e.Label, (x1 + x2) / 2, below + 14, e.Dashed, e.Arrow));
                    height = Math.Max(height, below + (e.Label.Length > 0 ? 24 : 12));
                }
                else
                {
                    double beside = boxes.Values.Max(x => x.X + x.Width) + 26 * backCount;
                    double y1 = a.Y + a.Height / 2, y2 = b.Y + b.Height / 2;
                    lines.Add(new([a.X + a.Width, y1, beside, y1, beside, y2, b.X + b.Width + 4, y2], e.Label, beside + 6 + TextWidth(e.Label, 11) / 2, (y1 + y2) / 2, e.Dashed, e.Arrow));
                    width = Math.Max(width, beside + TextWidth(e.Label, 11) + 16);
                }
            }
        }
        return new(width, height, boxes.Values.ToArray(), lines.ToArray(), []);
    }

    static DiagramLayout SequenceLayout(Diagram diagram)
    {
        const double margin = 24, boxHeight = 36, row = 38;
        var widths = diagram.Nodes.Select(n => Math.Max(96, TextWidth(n.Label) + 32)).ToArray();
        // Each gap fits the longest message between neighbours.
        var centers = new double[widths.Length]; double x = margin;
        for (int i = 0; i < widths.Length; i++)
        {
            if (i > 0)
            {
                string a = diagram.Nodes[i - 1].Id, b = diagram.Nodes[i].Id;
                double label = diagram.Edges.Where(e => (e.From == a && e.To == b) || (e.From == b && e.To == a)).Select(e => TextWidth(e.Label, 11)).DefaultIfEmpty(0).Max();
                x = Math.Max(x, centers[i - 1] + Math.Max(150, label + 40) - widths[i] / 2);
            }
            centers[i] = x + widths[i] / 2; x += widths[i] + 24;
        }
        var boxes = diagram.Nodes.Select((n, i) => new DiagramBox(n.Id, n.Label, "box", centers[i] - widths[i] / 2, margin, widths[i], boxHeight)).ToArray();
        double top = margin + boxHeight + 26;
        var lines = new List<DiagramLine>();
        for (int k = 0; k < diagram.Edges.Count(); k++)
        {
            var e = diagram.Edges[k];
            int from = Array.FindIndex(diagram.Nodes, n => n.Id == e.From), to = Array.FindIndex(diagram.Nodes, n => n.Id == e.To);
            double y = top + k * row;
            if (from == to) lines.Add(new([centers[from], y - 6, centers[from] + 30, y - 6, centers[from] + 30, y + 8, centers[from] + 2, y + 8], e.Label, centers[from] + 36 + TextWidth(e.Label, 11) / 2, y + 4, e.Dashed, true));
            else lines.Add(new([centers[from], y, centers[to] + (to > from ? -2 : 2), y], e.Label, (centers[from] + centers[to]) / 2, y - 7, e.Dashed, true));
        }
        double bottom = top + Math.Max(1, diagram.Edges.Length) * row - 10;
        var lifelines = centers.Select(c => new DiagramLine([c, margin + boxHeight, c, bottom], "", 0, 0, true, false)).ToArray();
        double width = Math.Max(x - 24 + margin, lines.Select(l => l.LabelX + TextWidth(l.Label, 11) / 2 + margin).DefaultIfEmpty(0).Max());
        return new(width, bottom + margin, boxes, lines.ToArray(), lifelines);
    }

    static string N(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);
    static string Escape(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    /// <summary>The diagram as SVG, for Copy image, Save and mason.</summary>
    public static string Svg(DiagramLayout layout, string title = "Diagram")
    {
        var svg = new StringBuilder();
        svg.Append($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{N(layout.Width)}\" height=\"{N(layout.Height)}\" viewBox=\"0 0 {N(layout.Width)} {N(layout.Height)}\">");
        svg.Append($"<title>{Escape(title)}</title><defs><marker id=\"ar\" viewBox=\"0 0 10 10\" refX=\"9\" refY=\"5\" markerWidth=\"7\" markerHeight=\"7\" orient=\"auto\"><path d=\"M0 0 10 5 0 10z\" fill=\"#8A837A\"/></marker></defs>");
        svg.Append($"<rect width=\"{N(layout.Width)}\" height=\"{N(layout.Height)}\" fill=\"#FFFFFF\"/>");
        foreach (var l in layout.Lifelines) svg.Append($"<path d=\"M{N(l.Points[0])} {N(l.Points[1])}V{N(l.Points[3])}\" stroke=\"#DCD6CD\" stroke-dasharray=\"4 4\"/>");
        foreach (var b in layout.Boxes)
        {
            if (b.Shape == "diamond") svg.Append($"<path d=\"M{N(b.X + b.Width / 2)} {N(b.Y)}L{N(b.X + b.Width)} {N(b.Y + b.Height / 2)}L{N(b.X + b.Width / 2)} {N(b.Y + b.Height)}L{N(b.X)} {N(b.Y + b.Height / 2)}Z\" fill=\"#F6F4F0\" stroke=\"#DCD6CD\"/>");
            else svg.Append($"<rect x=\"{N(b.X)}\" y=\"{N(b.Y)}\" width=\"{N(b.Width)}\" height=\"{N(b.Height)}\" rx=\"{(b.Shape is "round" or "circle" ? N(b.Height / 2) : "8")}\" fill=\"#F6F4F0\" stroke=\"#DCD6CD\"/>");
            svg.Append($"<text x=\"{N(b.X + b.Width / 2)}\" y=\"{N(b.Y + b.Height / 2 + 4)}\" font-family=\"Cascadia Mono, JetBrains Mono, monospace\" font-size=\"12\" text-anchor=\"middle\" fill=\"#1F1D1A\">{Escape(b.Label)}</text>");
        }
        foreach (var l in layout.Lines)
        {
            var d = new StringBuilder("M" + N(l.Points[0]) + " " + N(l.Points[1]));
            for (int i = 2; i + 1 < l.Points.Length; i += 2) d.Append(" L" + N(l.Points[i]) + " " + N(l.Points[i + 1]));
            svg.Append($"<path d=\"{d}\" fill=\"none\" stroke=\"#8A837A\" stroke-width=\"1.4\"{(l.Dashed ? " stroke-dasharray=\"4 3\"" : "")}{(l.Arrow ? " marker-end=\"url(#ar)\"" : "")}/>");
            if (l.Label.Length > 0) svg.Append($"<text x=\"{N(l.LabelX)}\" y=\"{N(l.LabelY)}\" font-family=\"Segoe UI, Inter, sans-serif\" font-size=\"11\" text-anchor=\"middle\" fill=\"#5E5850\">{Escape(l.Label)}</text>");
        }
        return svg.Append("</svg>").ToString();
    }
}

/// <summary>What the chat and Ask prompts teach the model about drawable blocks (rich-replies.md).</summary>
public static class RichReplies
{
    /// <summary>The line under a block that is shown as its source because it can't be read or drawn (docs/design/review-fixes.md §10).</summary>
    public const string Undrawn = "This block could not be drawn.";

    /// <summary>A chart or diagram as mason saves it: its title, a file name and the SVG; or no SVG, and the line that goes under its source.</summary>
    public static (string Title, string Name, string? Svg, string Note) Picture(string language, string source)
    {
        try
        {
            if (language == "chart") { var chart = RichCharts.Parse(source); return (chart.Title, RichCharts.Slug(chart.Title), RichCharts.Svg(chart), ""); }
            var diagram = Mermaid.Parse(source);
            return ("", "diagram-" + RichCharts.Slug(string.Join(" ", diagram.Nodes.Take(3).Select(n => n.Label))), Mermaid.Svg(Mermaid.Layout(diagram)), "");
        }
        catch (NotSupportedException) { return ("", "", null, Mermaid.Unsupported); }
        catch (Exception) { return ("", "", null, Undrawn); }
    }

    public const string Guide = "When a chart or diagram helps, draw it with a fenced block. A chart: ```chart with JSON {\"kind\":\"bar\",\"title\":\"Revenue by month\",\"x\":[\"Jan\",\"Feb\"],\"series\":[{\"name\":\"Revenue\",\"values\":[4200,5100]}],\"unit\":\"$\"}; kinds are bar, line, area, donut and number. A diagram: ```mermaid with a flowchart (flowchart LR or TD) or a sequenceDiagram. Put tables in Markdown. When code comes from a project file, name it on the fence: ```js path=src/app.js:18-22.";
}

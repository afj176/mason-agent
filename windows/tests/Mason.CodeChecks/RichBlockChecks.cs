using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mason;
using Mason.Code;

/// <summary>docs/design/review-fixes.md §10: whatever a model writes in a chart, a diagram, a table or a code block's opening
/// line, it is drawn or shown as its source, and the rest of the reply shows as usual. The cases Linux and the Mac run too
/// (shared/tests/rich-blocks.json), random damage of good blocks, and the limits that keep a huge block from holding up the window.</summary>
static class RichBlockChecks
{
    /// <summary>What the app and mason work out for a reply before it is on screen: "drawn" or "source" for each chart, diagram
    /// and table. Only a block that can't be drawn may say so; anything else that is thrown, or a place that is no number, fails.</summary>
    static List<string> Look(string reply)
    {
        var seen = new List<string>();
        CodeStreamText.OpenTable(reply[CodeStreamText.BlockBoundary(reply)..]);
        foreach (var block in ChatContent.Blocks(reply))
        {
            var fence = block.Kind == "code" ? RichFence.Parse(block.Info.Length > 0 ? block.Info : block.Language, block.Before) : null;
            try
            {
                if (fence is { Language: "chart" }) { Numbers(RichCharts.Svg(RichCharts.Parse(block.Text))); seen.Add("drawn"); }
                else if (fence is { Language: "mermaid" }) { var layout = Mermaid.Layout(Mermaid.Parse(block.Text)); Finite(layout); Numbers(Mermaid.Svg(layout)); seen.Add("drawn"); }
                else if (fence != null) { _ = fence.Label; foreach (var line in block.Text.Split('\n')) RichCode.Tokens(line, fence.Language); }
                else if (block.Kind == "table")
                {
                    var table = RichTables.Parse(block.Text);
                    foreach (var row in table.Rows.Append(table.Header)) foreach (var cell in row) RichInline.Spans(cell);
                    foreach (bool rules in new[] { true, false }) foreach (var line in table.Columns(rules, 100)) _ = line.Length;
                    _ = table.Markdown() + table.Csv();
                    seen.Add("drawn");
                    if (Enumerable.Range(1, table.Header.Length - 1).Any(table.Numeric)) { try { Numbers(RichCharts.Svg(RichTables.Chart(table))); } catch (FormatException) { } }
                }
                else if (block.Kind == "list") foreach (var item in MarkdownList.Items(block.Text)) RichInline.Spans(item.Text);
                else RichInline.Spans(block.Text);
            }
            catch (Exception e) when (e is FormatException or NotSupportedException) { seen.Add("source"); }
        }
        return seen;
    }
    static void Numbers(string svg) { if (Regex.Matches(svg, " (?:x|y|x1|x2|y1|y2|d|points|width|height|rx)=\"([^\"]*)\"").Any(m => m.Groups[1].Value.Contains("NaN") || m.Groups[1].Value.Contains("Infinity") || m.Groups[1].Value.Contains('∞'))) throw new InvalidOperationException("a place in the drawing is no number"); }
    static void Finite(DiagramLayout layout)
    {
        if (layout.Boxes.SelectMany(b => new[] { b.X, b.Y, b.Width, b.Height }).Concat(layout.Lines.Concat(layout.Lifelines).SelectMany(l => l.Points.Append(l.LabelX).Append(l.LabelY))).Append(layout.Width).Append(layout.Height).Any(v => !double.IsFinite(v)))
            throw new InvalidOperationException("a place in the diagram is no number");
    }
    /// <summary>The reply around a block, or what went wrong.</summary>
    static string Try(string reply)
    {
        try { return string.Join(",", Look(reply)); }
        catch (Exception e) { return e.GetType().Name + ": " + e.Message; }
    }
    static string Block(string language, string source) => "Before.\n\n```" + language + "\n" + source + "\n```\n\nAfter.";
    static string Shown(string text) => JsonSerializer.Serialize(text.Length > 160 ? text[..160] + "…" : text);

    static readonly string[] Good =
    [
        Block("chart", """{"kind":"bar","title":"Revenue by month","x":["Jan","Feb","Mar"],"series":[{"name":"Revenue","values":[4200,5100,6050]},{"name":"Costs","values":["$3,100",2900,3300.5]}],"unit":"$"}"""),
        Block("chart", """{"type":"line","title":"Users","x":"day","y":["users"],"data":[{"day":"Mon","users":3},{"day":"Tue","users":5}]}"""),
        Block("chart", """{"kind":"donut","x":["a","b"],"series":[{"name":"Share","values":[40,60]}],"unit":"%"}"""),
        Block("chart", """{"kind":"number","series":[{"name":"Total","values":[1,2,3]}]}"""),
        Block("mermaid", "flowchart LR\n  A[Cart] --> B{Paid?}\n  B -->|yes| C(Ship it)\n  B -.->|no| A\n  C & D[[Log]] == slow ==> E[(Store)]\n  E --- F((Done)); F --> G([End])"),
        Block("mermaid", "graph TD\n  start-node[\"Say (hello)\"]-->end_node{{Ready}}\n  end_node -- then --> start-node\n  %% a note\n  subgraph one\n  end"),
        Block("mermaid", "sequenceDiagram\n  participant B as Browser\n  actor S\n  B->>S: POST /pay\n  S-->>B: 200 OK\n  S->>S: log\n  Note over B,S: done"),
        "| Plan | Revenue | Note |\n|---|---:|:---:|\n| Starter | $4,200 | slow |\n| **Team** | $5,100 | `x` |\n| Refunds | -$300 | a \\| b |\n",
        "In `src/checkout.js` (lines 18-22):\n```js path=src/checkout.js:18-22\nconst total = sum(items, 3); // done\nlet s = `a ${b}`;\n```\n",
        "# Title\n\nSome **bold**, *italic*, `logs/app.log:2026`, [a link](https://example.com/a?b=c) and __strong__ text.\n\n- one\n  - two\n    continued\n1. three\n\n> quote\n",
    ];
    static readonly string[] Bits =
    [
        "(", ")", "[", "]", "{", "}", "<", ">", "|", "\"", "'", "`", "```", "```chart\n", "```mermaid\n", "*", "**", "_", "#", ":", ";", ",", "-", "--", "---", "-->", "|---|", "->>", "==", "&", "%", "$", "\\", "/", "\n", "\r", "\r\n", "\t", " ", "          ",
        "null", "[]", "{}", "[[]]", "true", "1e999", "-1e300", "1e16", "0.0000000000000001", "-5", "NaN", "99999999999999999999", ":20261223101500", "\\u0000", "\\ud800", "\0", "\ud800", "\udc00", "é", "日本語", "😀", "<br>", "() => x", "A --> A", "data", "series", "values",
    ];

    /// <summary>A good reply with one to four things done to it: a piece lost, doubled, moved or cut off, or something put in.</summary>
    static string Damage(Random random)
    {
        var text = Good[random.Next(Good.Length)];
        for (int i = random.Next(1, 5); i > 0; i--)
        {
            int at = random.Next(text.Length + 1), to = Math.Min(text.Length, at + random.Next(1, 24)); var bit = Bits[random.Next(Bits.Length)];
            text = random.Next(7) switch
            {
                0 => text[..at] + text[to..],
                1 => text[..to] + text[at..],
                2 => text[..at],
                3 => text[..at] + string.Concat(Enumerable.Repeat(bit, random.Next(1, 200))) + text[at..],
                4 => text[to..] + text[at..to] + text[..at],
                _ => text[..at] + bit + text[to..]
            };
        }
        return text;
    }

    static string Shared(string name)
    {
        string? root = AppContext.BaseDirectory;
        while (root != null && !File.Exists(Path.Combine(root, "shared", "tests", name))) root = Path.GetDirectoryName(root);
        return File.ReadAllText(Path.Combine(root!, "shared", "tests", name));
    }

    public static void Run(Action<bool, string> check)
    {
        // The cases every platform runs.
        using (var shared = JsonDocument.Parse(Shared("rich-blocks.json")))
        {
            var results = shared.RootElement.GetProperty("blocks").EnumerateArray().Select(b => (Language: b.GetProperty("language").GetString()!, Source: b.GetProperty("source").GetString()!))
                .Select(b => (b.Language, b.Source, Saw: Try(Block(b.Language, b.Source)))).ToArray();
            var wrong = results.Where(r => r.Saw is not ("drawn" or "source" or "")).ToArray();
            check(results.Length >= 29 && wrong.Length == 0, $"each of the {results.Length} blocks all platforms share is drawn or shown as its source" + string.Concat(wrong.Take(4).Select(w => "\n     " + Shown(w.Source) + ": " + w.Saw)));
            check(results.Where(r => r.Language == "chart").All(r => r.Saw == "source"), "none of the shared charts can be drawn: each shows as its source");
            var lines = shared.RootElement.GetProperty("text").GetProperty("lines").EnumerateArray().Select(l => l.GetString()!).ToArray();
            check(lines.All(l => Try(l + "\n\nAfter.") is "" or "drawn") && Try(string.Join("\n\n", lines)) is "" or "drawn", "file names with long numbers, a short table row and a line of dashes in the reply's own text show");
        }

        // The rest of the reply is as usual around a block that can't be drawn.
        check(Try("Here:\n\n" + Block("chart", """{"type":"bar","data":[null]}""") + "\n\n" + Good[0] + "\n\n" + Good[7]) == "source,drawn,drawn", "a chart that can't be drawn leaves the chart and the table after it as they are");

        // Good blocks with random damage. The seed is fixed, so a failure comes back.
        var random = new Random(20261223); var failed = new List<string>(); int drawn = 0; var slowest = TimeSpan.Zero;
        for (int i = 0; i < 6000; i++)
        {
            var reply = Damage(random); var clock = Stopwatch.StartNew(); var saw = Try(reply);
            if (clock.Elapsed > slowest) slowest = clock.Elapsed;
            if (saw.Contains("drawn")) drawn++;
            if (saw.Contains(':')) failed.Add($"#{i} {Shown(reply)}: {saw}");
        }
        check(failed.Count == 0, "6,000 damaged replies are drawn or shown as their source" + (failed.Count == 0 ? "" : $": {failed.Count} failed\n     " + string.Join("\n     ", failed.Take(5))));
        check(drawn > 1000, $"most of the damaged replies still draw something ({drawn})");
        check(slowest < TimeSpan.FromSeconds(2), $"no damaged reply takes long to read (the slowest {slowest.TotalMilliseconds:0} ms)");

        // Good blocks are read as before.
        check(Good.Select(Try).SequenceEqual(["drawn", "drawn", "drawn", "drawn", "drawn", "drawn", "drawn", "drawn", "", ""]), "every good block is drawn: " + string.Join(" / ", Good.Select(Try)));
        var shapes = Mermaid.Parse("flowchart LR\nA[Cart]-->B(Round)-->C{Paid?}-->D((Go))-->E([Pill])-->F[[Sub]]-->G[(Data)]-->H{{Hex}}-->I>Flag]\nJ[\"Call (now)\"] --> K[ spaced ] --> L[two<br>lines] --> M");
        check(string.Join(" ", shapes.Nodes.Select(n => n.Id + ":" + n.Shape + ":" + n.Label)) == "A:box:Cart B:round:Round C:diamond:Paid? D:circle:Go E:round:Pill F:box:Sub G:box:Data H:diamond:Hex I:box:Flag J:box:Call (now) K:box:spaced L:box:two lines M:box:M",
            "every shape of box keeps its shape and label: " + string.Join(" ", shapes.Nodes.Select(n => n.Id + ":" + n.Shape + ":" + n.Label)));
        static string Labels(string source) => string.Join("|", Mermaid.Parse("flowchart TD\n" + source).Nodes.Select(n => n.Label));
        check(Labels("A --> B(() => load)") == "A|() => load" && Labels("A[[] returned] --> B") == "[] returned|B" && Labels("A[items[0]] --> B{f(x)}") == "items[0]|f(x)" && Labels("A[\"a ] b\"] --> B(\"g()\")") == "a ] b|g()",
            "a label may hold brackets of its own: " + Labels("A --> B(() => load)") + ", " + Labels("A[[] returned] --> B") + ", " + Labels("A[items[0]] --> B{f(x)}") + ", " + Labels("A[\"a ] b\"] --> B(\"g()\")"));
        var fence = RichFence.Parse("logs/app.log:20261223101500");
        check(fence.Path == "logs/app.log" && fence.From == null && RichFence.Parse("src/app.ts:99999999999999999999:88").Path == "src/app.ts" && RichFence.Parse("src/a.js:3-99999999999").From == 3,
            "a number too long for a line leaves the file's name and no line");
        Limits(check);
    }

    static void Limits(Action<bool, string> check)
    {
        // Numbers: finite, and within ±1e15.
        string Rows(string number) => Try(Block("chart", """{"type":"line","data":[{"x":"a","y":1},{"x":"b","y":""" + number + "}]}"));
        string Series(string number) => Try(Block("chart", """{"kind":"line","x":["a","b"],"series":[{"name":"S","values":[1,""" + number + "]}]}"));
        check(new[] { "1e15", "-1e15", "999999999999999", "0", "1e-320" }.All(n => Rows(n) == "drawn" && Series(n) == "drawn"), "numbers up to 1e15 above and below zero are drawn");
        check(new[] { "1e16", "-1e16", "1e300", "1e999", "99999999999999999999" }.All(n => Rows(n) == "source" && Series(n) == "source"), "a number beyond 1e15, or not finite, isn't drawn");
        check(Series("\"$9,999,999,999,999,999\"") == "source" && Series("\"NaN\"") == "source" && Series("\"$5,100\"") == "drawn", "a number written as text has the same limits");
        check(RichTables.TryChart(RichTables.Parse("| a | b |\n|---|---|\n| x | 1e300 |\n| y | 2 |")) == null && RichTables.TryChart(RichTables.Parse("| a | b |\n|---|---|\n| x | 3 |")) != null && RichTables.TryChart(RichTables.Parse("| a | b |\n|---|---|\n| x | y |")) == null,
            "“Chart it” is offered only for a table that can be charted");

        // Sizes: each stated in RichLimits; one more than the limit isn't drawn.
        string Points(int n) => Block("chart", "{\"kind\":\"bar\",\"series\":[{\"name\":\"S\",\"values\":[" + string.Join(",", Enumerable.Range(1, n)) + "]}]}");
        string Many(int n) => Block("chart", "{\"kind\":\"bar\",\"series\":[" + string.Join(",", Enumerable.Repeat("{\"name\":\"S\",\"values\":[1]}", n)) + "]}");
        string Chain(int n) => Block("mermaid", "flowchart TD\n" + string.Join("\n", Enumerable.Range(1, n - 1).Select(i => $"N{i} --> N{i + 1}")));
        string Arrows(int n) => Block("mermaid", "flowchart TD\n" + string.Join("\n", Enumerable.Repeat("A --> B", n)));
        string Talk(int n) => Block("mermaid", "sequenceDiagram\n" + string.Join("\n", Enumerable.Repeat("A->>B: hi", n)));
        string People(int n) => Block("mermaid", "sequenceDiagram\n" + string.Join("\n", Enumerable.Range(1, n).Select(i => "participant P" + i)));
        string Named(int n) => Block("mermaid", "flowchart TD\nA[" + new string('x', n) + "] --> B");
        string Wide(int n) => "|" + string.Concat(Enumerable.Repeat(" a |", n)) + "\n|" + string.Concat(Enumerable.Repeat("---|", n)) + "\n|" + string.Concat(Enumerable.Repeat(" 1 |", n)) + "\n";
        foreach (var (what, make, most) in new (string, Func<int, string>, int)[] { ("values in a chart", Points, RichLimits.Points), ("series in a chart", Many, RichLimits.Series), ("boxes in a flowchart", Chain, RichLimits.Boxes), ("arrows in a flowchart", Arrows, RichLimits.Arrows),
            ("messages in a sequence", Talk, RichLimits.Messages), ("participants in a sequence", People, RichLimits.Participants), ("characters in a label", Named, RichLimits.Label), ("columns in a table", Wide, RichLimits.Columns) })
            check(Try(make(most)) == "drawn" && Try(make(most + 1)) == "source", $"{most} {what} are drawn, one more shows as source ({Try(make(most))}, {Try(make(most + 1))})");

        static int Shown(int columns, int rows) => RichLimits.Rows(new(new string[columns], Enumerable.Repeat(new string[columns], rows).ToArray()), 200, RichLimits.Cells);
        check(Shown(3, 12) == 12 && Shown(20, 300) == 200 && Shown(50, 200) == 80 && Shown(3, 0) == 0, "a table shows 200 rows, and fewer when it has many columns");

        // A huge or twisted block is answered at once, so the window never waits for it.
        var slow = new List<string>();
        foreach (var (name, reply) in new (string, string)[]
        {
            ("a diagram of 100,000 boxes", Chain(100_000)), ("a label of a million characters", Named(1_000_000)), ("an arrow with thousands of spaces", Block("mermaid", "flowchart TD\nA --" + new string(' ', 1_900) + "x")),
            ("a message with thousands of spaces", Block("mermaid", "sequenceDiagram\nA" + new string(' ', 900) + "->>" + new string(' ', 900) + "B")), ("a chart of a million values", Points(1_000_000)),
            ("a table rule of 100,000 dashes", "| a | b |\n" + new string('-', 100_000) + "x\n| 1 | 2 |"), ("a table rule of 100,000 spaces", "| a | b |\n" + new string(' ', 100_000) + "x\n| 1 | 2 |"),
            ("a table of 5,000 columns", Wide(5_000)), ("100,000 open brackets", new string('[', 100_000)), ("100,000 stars", string.Concat(Enumerable.Repeat("*a ", 50_000))), ("a line of code of 200,000 characters", "```js\n" + string.Concat(Enumerable.Repeat("'a\\\\", 50_000)) + "\n```"),
        })
        {
            var clock = Stopwatch.StartNew(); var saw = Try(reply);
            if (clock.Elapsed > TimeSpan.FromSeconds(3) || saw.Contains(':')) slow.Add($"{name}: {clock.Elapsed.TotalSeconds:0.0} s, {saw}");
        }
        check(slow.Count == 0, "huge and twisted blocks are answered at once" + string.Concat(slow.Select(s => "\n     " + s)));

        // mason saves charts and diagrams as pictures; one that can't be drawn keeps its source and the same line.
        check(RichReplies.Picture("mermaid", "flowchart TD\nA --> B(() => load)") is { Svg: not null, Name: "diagram-a-load", Note: "" } && RichReplies.Picture("chart", "{\"kind\":\"bar\",\"title\":\"Up\",\"series\":[{\"values\":[1]}]}") is { Svg: not null, Title: "Up", Name: "up" }
            && RichReplies.Picture("chart", "{\"type\":\"bar\",\"data\":[null]}") is { Svg: null, Note: "This block could not be drawn." } && RichReplies.Picture("mermaid", "flowchart") is { Svg: null, Note: "This block could not be drawn." }
            && RichReplies.Picture("mermaid", "gantt\ntitle x") is { Svg: null, Note: Mermaid.Unsupported }, "in the terminal a block that can't be drawn says “This block could not be drawn.”");

        // The design tab reads sizes and knobs from pages a model wrote.
        static DesignFrame Frame(string name, string text) => CodeDesign.Describe("design/" + name, "design", text);
        check(Frame("a.html", "<meta name=\"mason:frame\" content=\"99999999999x5\">") is { Width: 8192, Height: 16 } && Frame("b.svg", "<svg viewBox=\"0 0 1.2.3 40\"></svg>") is { Width: > 0, Height: > 0 } && Frame("c.svg", "<svg viewBox=\"0 0 64 48\"></svg>") is { Width: 64, Height: 48 }
            && Frame("d.svg", "<svg width=\"1..\" height=\"9\"></svg>") is { Width: > 0, Height: > 0 }, "a page or picture that states an impossible size still shows");
        var knobs = CodeDesign.FrameKnobs("--gap: 12px; /* knob: Gap, 40–4 */ --size: " + new string('9', 400) + "px; /* knob: Size */ --in: 8px; /* knob: In, 0–24 */", "design/a.html");
        check(knobs.Count == 3 && knobs[0] is { Min: 4, Max: 40 } && knobs[1] is { Min: null, Max: null } && knobs[2] is { Min: 0, Max: 24 }, "a knob's range written the other way round is turned, and one without an end has no slider");
    }
}

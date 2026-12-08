using System.Diagnostics;
using Mason;
using Mason.Code;

/// <summary>
/// docs/design/steps-and-rewind.md and rich-replies.md on Windows, without a model: rewind to before a message (files
/// only, conversation only, both, and a file changed since), the Changes filter's sets, a session saved with the old
/// Moments tab, the steps under "Worked …", and the reply blocks (chart JSON, Mermaid, code headers, tables).
/// </summary>
internal static class StepsVisualsChecks
{
    sealed record Fixture(CodeStore Store, CodeSession Session, string Workspace, CodeTurn[] Requests) : IDisposable
    {
        public string Read(string name) => File.Exists(Path.Combine(Workspace, name)) ? File.ReadAllText(Path.Combine(Workspace, name)) : "<missing>";
        public void Dispose() => Store.Dispose();
    }

    /// <summary>A session of three requests, each with snapshots, two replies' worth of messages and one activity per file.</summary>
    static Fixture Build(string root, string name)
    {
        var folder = Path.Combine(root, name);
        var settings = Path.Combine(folder, "profile"); var workspace = Path.Combine(folder, "project");
        Directory.CreateDirectory(settings); Directory.CreateDirectory(workspace);
        var store = new CodeStore(Path.Combine(folder, "sessions"), settings);
        var session = store.New(workspace);
        void Write(string file, string text) => File.WriteAllText(Path.Combine(workspace, file), text);
        Write("a.txt", "a0\n");
        var steps = new (string Request, (string File, string Text)[] Files)[]
        {
            ("Add the header", [("a.txt", "a1\n"), ("b.txt", "b1\n")]),
            ("Make the atmosphere slider bigger and easier to use", [("a.txt", "a2\n"), ("c.txt", "c2\n")]),
            ("Tidy up", [("b.txt", "b3\n")]),
        };
        var requests = new List<CodeTurn>();
        foreach (var (request, files) in steps)
        {
            var turn = new CodeTurn { Text = request, MessageIndex = session.Messages.Count, FirstActivity = session.Activities.Count, FirstCaught = session.Caught.Count };
            turn.SnapshotBefore = CodeSnapshots.Capture(settings, workspace).Id;
            session.Messages.Add(new("user", request));
            foreach (var (file, text) in files)
            {
                var full = Path.Combine(workspace, file);
                string? before = File.Exists(full) ? File.ReadAllText(full) : null;
                Write(file, text);
                session.Activities.Add(new() { Tool = before == null ? "create_file" : "replace_file", Arguments = "{\"path\":\"" + file + "\",\"content\":\"" + text.TrimEnd() + "\"}", State = "Completed", Result = "Wrote " + file });
                turn.Edits.Add(new(file, before, false, CodeProtocol.Hash(System.Text.Encoding.UTF8.GetBytes(text))));
                var change = session.Changes.LastOrDefault(c => c.Path == file && !c.Restored);
                if (change == null) session.Changes.Add(change = new CodeChange { Path = file, Before = before });
                change.After = text; change.AfterHash = new CodeWorkspace(workspace).Read(file).Sha256; change.Decision = null;
            }
            turn.SnapshotAfter = CodeSnapshots.Capture(settings, workspace).Id;
            session.Turns.Add(turn); requests.Add(turn);
            session.Messages.Add(new("assistant", "Done: " + request));
            session.Turns.Add(new CodeTurn { Role = "assistant", Text = "Done: " + request });
        }
        session.State = "Completed";
        store.Save(session);
        return new(store, session, workspace, requests.ToArray());
    }

    internal static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "steps-visuals-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);

        // §4 Rewind to here: the plan for the second message of three.
        using (var f = Build(root, "plan"))
        {
            var requests = CodeTurnRewind.Requests(f.Store, f.Session);
            check(requests.Select(r => r.Files).SequenceEqual([2, 2, 1]) && requests[1].Number == 2, "rewind lists your messages oldest first with the files each changed");
            var plan = CodeTurnRewind.Plan(f.Store, f.Session, f.Requests[1].Id);
            check(plan.Replies == 2 && plan.Files.Length == 3 && plan.CanFiles && plan.CanConversation, "rewinding to the second message would undo three files and remove two replies");
            check(plan.BothDetail == "Undo 3 files and remove 2 replies", "the default choice reads “Undo 3 files and remove 2 replies”");
            var c = plan.Files.Single(x => x.Path == "c.txt");
            check(c.Removed == 1 && c.Added == 0 && !c.Conflict, "each file chip carries its − and + counts");
            f.Session.State = "Running";
            bool stopped = false;
            try { CodeTurnRewind.Apply(f.Store, f.Session, f.Requests[1].Id, RewindScope.Both); } catch (InvalidOperationException e) { stopped = e.Message == "Stop the run first."; }
            check(stopped && f.Read("c.txt") == "c2\n", "rewind waits while a run is active: “Stop the run first.”");
        }

        // Files and conversation (the default).
        using (var f = Build(root, "both"))
        {
            var done = CodeTurnRewind.Apply(f.Store, f.Session, f.Requests[1].Id, RewindScope.Both);
            check(f.Read("a.txt") == "a1\n" && f.Read("b.txt") == "b1\n" && f.Read("c.txt") == "<missing>", "both: the files go back to before the message, later runs too");
            check(f.Session.Turns.Count == 2 && f.Session.Messages.Count == 2 && f.Session.Activities.Count == 2, "both: that message and everything after it leave the conversation and the model's context");
            check(done.Draft == f.Requests[1].Text && f.Session.Draft == f.Requests[1].Text, "both: your message goes back in the box");
            check(f.Session.Changes.Single(c => c.Path == "c.txt").Restored && f.Session.Changes.Single(c => c.Path == "a.txt").After == "a1\n", "both: the Changes list follows the files");
        }

        // Files only.
        using (var f = Build(root, "files"))
        {
            CodeTurnRewind.Apply(f.Store, f.Session, f.Requests[1].Id, RewindScope.Files);
            check(f.Read("a.txt") == "a1\n" && f.Read("b.txt") == "b1\n" && f.Read("c.txt") == "<missing>", "files only: the files go back");
            check(f.Session.Turns.Count == 6 && f.Requests[1].Undone && f.Requests[2].Undone && !f.Requests[0].Undone, "files only: the conversation stays and the later runs read as undone");
            check(f.Session.Messages[^1].Role == "user" && f.Session.Messages[^1].Content.Contains("rewound the files"), "files only: the model is told the files moved under it");
            var undo = CodeRewind.LatestRedoable(f.Session);
            check(undo != null, "files only: Redo can bring a rewound run back");
        }

        // Conversation only.
        using (var f = Build(root, "conversation"))
        {
            CodeTurnRewind.Apply(f.Store, f.Session, f.Requests[1].Id, RewindScope.Conversation);
            check(f.Read("a.txt") == "a2\n" && f.Read("b.txt") == "b3\n" && f.Read("c.txt") == "c2\n", "conversation only: the files are left as they are now");
            check(f.Session.Turns.Count == 2 && f.Session.Messages.Count == 2 && f.Session.Draft == f.Requests[1].Text, "conversation only: the later messages go and your message returns to the box");
        }

        // A file you edited yourself since is left alone and named.
        using (var f = Build(root, "conflict"))
        {
            File.WriteAllText(Path.Combine(f.Workspace, "c.txt"), "mine\n");
            var plan = CodeTurnRewind.Plan(f.Store, f.Session, f.Requests[1].Id);
            check(plan.Files.Single(x => x.Path == "c.txt").Conflict && plan.BothDetail == "Undo 2 files and remove 2 replies", "the plan marks a file you changed since and leaves it out of the count");
            var done = CodeTurnRewind.Apply(f.Store, f.Session, f.Requests[1].Id, RewindScope.Both);
            check(f.Read("c.txt") == "mine\n" && f.Read("a.txt") == "a1\n" && done.Files!.Conflicts.Contains("c.txt") && done.Summary.Contains("c.txt"), "a file you edited yourself since is kept and named");
        }

        // §3 the Changes filter.
        using (var f = Build(root, "changes"))
        {
            var thisRun = CodeChangeScopes.ThisRun(f.Store, f.Session);
            check(thisRun.Select(c => c.Path).SequenceEqual(["b.txt"]) && CodeChangeScopes.Default(f.Store, f.Session) == CodeChangeScope.ThisRun, "This run lists only the latest run's files and is the default after a run");
            check(CodeChangeDecisions.Listed(f.Session).Count == 3, "Whole session lists every file the session changed");
            check(CodeChangeScopes.Caption(f.Store, f.Session, CodeChangeScope.ThisRun, 1) == "From “Tidy up” · 1 file", "This run's caption names the request and the count");
            foreach (var change in f.Session.Changes.Where(c => c.Path != "b.txt")) change.Decision = CodeChangeDecisions.Kept;
            check(CodeChangeScopes.Footer(f.Store, f.Session, thisRun) == "1 to go. The 2 files from earlier runs were kept earlier — see them under Whole session.", "the footer says what is left and where the earlier runs' files are");
            CodeTurnRewind.Apply(f.Store, f.Session, f.Requests[2].Id, RewindScope.Files);
            check(CodeChangeScopes.LatestRun(f.Store, f.Session) == f.Requests[1], "after an undo This run means the latest run that still stands");
            check(!CodeChangeScopes.IsRepository(f.Workspace), "Not committed is not offered outside a Git repository");
        }

        // Not committed: the working tree against the last commit, read-only.
        var repo = Path.Combine(root, "repo"); Directory.CreateDirectory(repo);
        if (Git(repo, "init", "-q") && Write(repo, "app.js", "let a = 1;\n") && Git(repo, "add", ".") && Git(repo, "-c", "user.name=Mason Checks", "-c", "user.email=checks@example.invalid", "commit", "-q", "-m", "start"))
        {
            Write(repo, "app.js", "let a = 2;\n"); Write(repo, "new.js", "x\n");
            var rows = await CodeChangeScopes.NotCommitted(repo, CancellationToken.None);
            check(CodeChangeScopes.IsRepository(repo) && rows.Count == 2 && rows.Single(r => r.Path == "app.js").Before == "let a = 1;\n" && rows.Single(r => r.Path == "new.js").Before == null && rows.All(r => r.Decision == null),
                "Not committed shows each file against the last commit, without keep or undo marks");
        }
        else check(false, "git is available for the Not committed check");

        // §1 a session saved with a Moments tab opens on Changes, closed.
        {
            var folder = Path.Combine(root, "moments");
            var settings = Path.Combine(folder, "profile"); var workspace = Path.Combine(folder, "project");
            Directory.CreateDirectory(settings); Directory.CreateDirectory(workspace);
            Guid id;
            using (var store = new CodeStore(Path.Combine(folder, "sessions"), settings))
            {
                var session = store.New(workspace);
                session.Tabs.Add(new CodeTab { Kind = "activity", Target = "activity" });
                session.Tabs.Add(new CodeTab { Kind = "file", Target = "index.html" });
                session.SelectedTab = "activity:activity"; session.ViewerVisible = true;
                store.Save(session); id = session.Id;
            }
            using (var store = new CodeStore(Path.Combine(folder, "sessions"), settings))
            {
                var loaded = store.Sessions.Single(s => s.Id == id);
                check(loaded.Tabs.All(t => t.Kind != "activity") && loaded.Tabs.Count == 1 && !loaded.ViewerVisible && loaded.SelectedTab == "file:index.html",
                    "a session saved with a Moments tab loads without it, the side panel closed");
            }
        }

        // §2 the steps under "Worked …".
        using (var f = Build(root, "steps"))
        {
            var s = f.Session;
            s.Activities.Add(new() { Tool = "read_file", Arguments = "{\"path\":\"a.txt\"}", State = "Completed", Result = "a2" });
            s.Activities.Add(new() { Tool = "read_file", Arguments = "{\"path\":\"b.txt\"}", State = "Completed", Result = "b3" });
            s.Activities.Add(new() { Tool = "run_command", Arguments = "{\"executable\":\"C:\\\\tools\\\\npm.cmd\",\"arguments\":[\"test\"]}", State = "Completed", Result = "line\nok\nExit code: 0", At = DateTimeOffset.UtcNow });
            s.Activities.Add(new() { Tool = "read_file", Arguments = "{\"path\":\"c.txt\"}", State = "Completed", Result = "c2", At = DateTimeOffset.UtcNow.AddSeconds(2) });
            var rows = CodeSteps.For(s, 5, s.Activities.Count);
            check(rows.Count >= 3 && rows[0].Kind == CodeStepKind.Read && rows[0].Detail == "a.txt, b.txt", "consecutive reads are one row listing the files");
            var command = rows.First(r => r.Kind == CodeStepKind.Command);
            check(command.Label == "Ran" && command.Command != null && command.Command.StartsWith("npm") && !command.Failed, "a command row shows the command as typed, with the program named");
            var edits = CodeSteps.For(s, 0, 2);
            check(edits.Count == 1 && edits[0].Label == "Edited 2 files" && edits[0].Detail == "a.txt, b.txt", "an edit scene names its files");
            var terminal = CodeSteps.Terminal(s.Activities[7], 12);
            check(terminal.Command.StartsWith("npm") && !terminal.Failed, "the terminal box starts with the command and ends with how it finished");
        }

        // Rich replies: charts.
        var chart = RichCharts.Parse("{\"kind\":\"bar\",\"title\":\"Revenue by month\",\"x\":[\"Jan\",\"Feb\",\"Mar\"],\"series\":[{\"name\":\"Revenue\",\"values\":[4200,5100,6050]}],\"unit\":\"$\"}");
        check(chart.Kind == "bar" && chart.Title == "Revenue by month" && chart.X.Length == 3 && chart.Series.Single().Values[2] == 6050 && chart.Unit == "$", "a chart block's JSON reads into kind, title, labels, series and unit");
        check(RichCharts.Label(6050, "$") == "$6k" || RichCharts.Label(6050, "$").StartsWith("$6"), "chart values are labelled with their unit");
        check(RichCharts.Slug("Revenue by month") == "revenue-by-month" && RichCharts.Svg(chart).StartsWith("<svg"), "a chart saves as an SVG named from its title");
        static string Reason(string json) { try { RichCharts.Parse(json); return ""; } catch (FormatException e) { return e.Message; } }
        check(Reason("{\"kind\":\"bar\",") == "it isn't valid JSON", "a broken chart block says it isn't valid JSON");
        check(Reason("{\"kind\":\"bar\",\"x\":[\"a\",\"b\",\"c\",\"d\"],\"series\":[{\"name\":\"X\",\"values\":[1,2,3]}]}") == "series “X” has 3 values for 4 labels", "a chart with too few values says which series and how many");
        check(Reason("{\"kind\":\"radar\",\"series\":[{\"name\":\"X\",\"values\":[1]}]}").StartsWith("“radar”"), "an unknown chart kind is named");
        check(RichCharts.TryParse("[]", out _, out var why) == false && why.Length > 0, "TryParse gives the reason instead of throwing");

        // Mermaid.
        var flow = Mermaid.Parse("flowchart LR\n  A[Cart] --> B{Paid?}\n  B -->|yes| C(Ship it)\n  B -.->|no| A");
        check(flow.Kind == "flowchart" && flow.Direction == "LR" && flow.Nodes.Length == 3 && flow.Edges.Length == 3, "a flowchart reads its boxes and arrows");
        check(flow.Nodes.Single(n => n.Id == "B").Shape == "diamond" && flow.Nodes.Single(n => n.Id == "C").Label == "Ship it" && flow.Edges.Any(e => e.Label == "yes") && flow.Edges.Any(e => e.Dashed), "shapes, labels, edge words and dashed arrows are kept");
        var layout = Mermaid.Layout(flow);
        bool overlap = layout.Boxes.Any(a => layout.Boxes.Any(b => a != b && a.X < b.X + b.Width && b.X < a.X + a.Width && a.Y < b.Y + b.Height && b.Y < a.Y + a.Height));
        check(layout.Boxes.Length == 3 && !overlap && layout.Lines.Length == 3 && layout.Width > 0, "the flowchart is laid out without overlapping boxes");
        var dashes = Mermaid.Parse("graph TD\n  start-node-->end_node");
        check(dashes.Nodes.Select(n => n.Id).SequenceEqual(["start-node", "end_node"]) && dashes.Direction == "TD", "ids with dashes and arrows without spaces read correctly");
        var sequence = Mermaid.Parse("sequenceDiagram\n  Browser->>Server: POST /pay\n  Server-->>Browser: 200 OK");
        check(sequence.Kind == "sequence" || sequence.Kind == "sequenceDiagram", "a sequence diagram reads");
        check(sequence.Nodes.Length == 2 && sequence.Edges.Length == 2 && Mermaid.Layout(sequence).Lifelines.Length == 2, "a sequence diagram has a lifeline per participant");
        bool unsupported = false;
        try { Mermaid.Parse("gantt\n  title Plan"); } catch (NotSupportedException e) { unsupported = e.Message == Mermaid.Unsupported; }
        check(unsupported && Mermaid.Unsupported == "This kind of diagram isn't drawn yet", "other diagram kinds show as code with “This kind of diagram isn't drawn yet”");

        // Code headers.
        var fence = RichFence.Parse("js path=src/checkout.js:18-22");
        check(fence.Language == "js" && fence.Path == "src/checkout.js" && fence.From == 18 && fence.To == 22 && fence.Label == "src/checkout.js · lines 18–22", "a code block's header shows the file and lines from path=");
        var before = RichFence.Parse("Python", "In `App/Main.py` (lines 3-5):");
        check(before.Path == "App/Main.py" && before.From == 3 && before.To == 5 && before.Language == "python", "a path on the line before the block is used, with its case kept");
        check(RichFence.Parse("csharp").Label == "csharp" && RichFence.Parse("").Label == "Code" && RichFence.Parse("bash", "Run this:").Path == null, "without a path the header shows the language");
        var tokens = RichCode.Tokens("const total = sum(items, 3); // done", "js");
        check(tokens.Any(t => t.Kind == RichTokenKind.Keyword && t.Text == "const") && tokens.Any(t => t.Kind == RichTokenKind.Function && t.Text == "sum") && tokens.Any(t => t.Kind == RichTokenKind.Number && t.Text == "3") && tokens.Any(t => t.Kind == RichTokenKind.Comment),
            "code is coloured by language: keywords, functions, numbers and comments");

        // Tables.
        var table = RichTables.Parse("| Plan | Revenue | Note |\n|---|---:|---|\n| Starter | $4,200 | slow |\n| Team | $5,100 | |\n| Refunds | -$300 | refund |");
        check(table.Header.Length == 3 && table.Rows.Length == 3 && table.Numeric(1) && !table.Numeric(2) && RichTables.Number("-$300") == -300, "a table reads with its number columns found");
        var charted = RichTables.Chart(table);
        check(charted.Kind == "bar" && charted.Series.Single().Name == "Revenue" && charted.Unit == "$", "Chart it draws bars for one number column");
        var dated = RichTables.Chart(RichTables.Parse("| Date | Users |\n|---|---|\n| 2026-01-01 | 3 |\n| 2026-02-01 | 5 |"));
        check(dated.Kind == "line", "Chart it draws a line for dates");
        check(table.Csv().StartsWith("Plan,Revenue,Note") && table.Markdown().StartsWith("| Plan"), "a table copies as Markdown, or CSV with Shift");
        var columns = table.Columns(false, 80).ToArray();
        check(columns.Length == 5 && columns.All(l => !l.Contains('│')) && columns[2].Contains("$4,200"), "piped, a table prints as aligned columns without box rules");
        check(table.Columns(true, 80).Any(l => l.Contains('┌')), "on a terminal the columns get box rules");

        // Table cells: inline Markdown is drawn (bold, italic, code, links), never shown as raw ** markers.
        var spans = RichInline.Spans("**Temporary structures** hold *wet* concrete; see `forms.md` or [the guide](https://example.com/g).");
        check(spans.Any(s => s is { Kind: RichInlineKind.Bold, Text: "Temporary structures" }) && spans.Any(s => s is { Kind: RichInlineKind.Italic, Text: "wet" })
            && spans.Any(s => s is { Kind: RichInlineKind.Code, Text: "forms.md" }) && spans.Any(s => s is { Kind: RichInlineKind.Link, Text: "the guide", Url: "https://example.com/g" })
            && !string.Concat(spans.Select(s => s.Text)).Contains('*'), "a table cell's bold, italic, code and link are read, without their markers");
        check(RichInline.Spans("2 * 3 * 4 and snake_case_name").All(s => s.Kind == RichInlineKind.Plain), "a lone star or an underscore inside a word stays text");
        check(RichInline.Spans("__Strong__")[0] is { Kind: RichInlineKind.Bold, Text: "Strong" } && RichInline.Spans("").Count == 1, "__bold__ is bold; an empty cell is one empty run");
        var bolded = RichTables.Parse("| **Stage** | Cost |\n|---|---:|\n| **Temporary structures** | **$1,200** |\n| Forms, *reused* | $300 |");
        check(bolded.Numeric(1) && bolded.Csv() == "Stage,Cost\r\nTemporary structures,\"$1,200\"\r\n\"Forms, reused\",$300\r\n"
            && bolded.Markdown().Contains("**Temporary structures**"), "CSV drops the ** and * markers; Markdown keeps them; a bold number is still a number");
        // Column widths: numbers keep their width, a short text column keeps its, the long one takes the rest and wraps.
        var widths = RichTableLayout.Widths([180, 1400], [false, false], 700);
        check(widths[0] == 180 && widths[1] == 520, $"a two-column text table fills the card: the short column keeps its width, the long one wraps in the rest ({widths[0]}, {widths[1]})");
        var mixed = RichTableLayout.Widths([900, 90, 900], [false, true, false], 700);
        check(mixed[1] == 90 && mixed[0] == 305 && mixed[2] == 305, $"numbers keep their width and two long text columns share the rest ({string.Join(", ", mixed)})");
        check(RichTableLayout.Widths([100, 200], [false, true], 700).SequenceEqual([100.0, 200.0]), "a table that fits keeps its natural widths");
        check(RichTableLayout.Widths([900, 900, 900, 900, 900, 900], new bool[6], 400).All(w => w == 140), "too many long columns stay readable and the table scrolls sideways");
    }

    static bool Write(string folder, string name, string text) { File.WriteAllText(Path.Combine(folder, name), text); return true; }

    static bool Git(string folder, params string[] args)
    {
        try
        {
            var info = new ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            foreach (var arg in args) info.ArgumentList.Add(arg);
            using var process = Process.Start(info)!;
            process.StandardOutput.ReadToEnd(); process.StandardError.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return false; }
    }
}

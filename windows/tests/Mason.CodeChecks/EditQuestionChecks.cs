using System.Text.Json;
using Mason.Code;

/// <summary>What the question about an edit shows (docs/design/review-fixes.md §22): the changed lines, each with its sign, and in
/// the last line how many more there are.</summary>
static class EditQuestionChecks
{
    static CodeAction Tool(string name, object args) => new("", name, JsonSerializer.SerializeToElement(args));
    sealed class Script(params CodeAction[] steps) : ICodeModel
    {
        int step;
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct) =>
            Task.FromResult(step < steps.Length ? steps[step++] : new CodeAction("All right, nothing is changed.", null, default));
    }
    static string Lines(int count, string word = "line") => string.Concat(Enumerable.Range(1, count).Select(i => word + " " + i + "\n"));

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "edit-question-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "sessions"), Path.Combine(root, "profile"));
        int made = 0;
        // What the question shows when the model asks for this step. The answer is No.
        async Task<string[]> Asked(CodeAction step, params (string Path, string Text)[] files)
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "project-" + ++made)).FullName;
            foreach (var (path, text) in files) File.WriteAllText(Path.Combine(folder, path), text);
            var session = store.New(folder); session.Mode = "build"; session.Permission = CodePermission.ReviewEdits;
            string[] shown = ["<nothing asked>"];
            await new CodeEngine(store, new Script([.. files.Select(f => Tool("read_file", new { path = f.Path })), step]), (request, _) => { shown = request.Detail.Split('\n'); return Task.FromResult(false); }, () => { })
                .Run(session, "Change the files", default);
            return shown;
        }
        void Is(IReadOnlyList<string> rows, string[] wanted, string name) => check(rows.SequenceEqual(wanted), name + ": " + string.Join(" | ", rows.Take(12).Select(r => r.Length > 90 ? r[..90] + "~" : r)) + (rows.Count > 12 ? " | " + rows.Count + " lines" : ""));

        // Every kind of edit shows its changed lines and nothing else.
        const string small = "one\ntwo\nthree\nfour\n";
        Is(await Asked(Tool("edit_file", new { path = "a.txt", old_text = "two\nthree", new_text = "two\nTHREE" }), ("a.txt", small)), ["- three", "+ THREE"], "an edit shows the changed line and the new one");
        Is(await Asked(Tool("edit_file", new { path = "a.txt", old_text = "o", new_text = "0", replace_all = true }), ("a.txt", small)), ["- one", "- two", "+ 0ne", "+ tw0", "- four", "+ f0ur"], "an edit of every match shows every line it changes");
        Is(await Asked(Tool("edit_file", new { path = "a.txt", edits = new[] { new { old_text = "one", new_text = "ONE" }, new { old_text = "four\n", new_text = "" } } }), ("a.txt", small)), ["- one", "+ ONE", "- four"], "several edits of one file");
        Is(await Asked(Tool("write_file", new { path = "a.txt", content = "one\ntwo\nthree\nfour\nfive\n" }), ("a.txt", small)), ["+ five"], "a file written again shows what is different");
        Is(await Asked(Tool("write_file", new { path = "new.txt", content = "first\n\nlast" })), ["+ first", "+ ", "+ last"], "a new file");
        Is(await Asked(Tool("edit_file", new { path = "a.txt", old_text = "one", new_text = "ONE" }), ("a.txt", small.Replace("\n", "\r\n"))), ["- one", "+ ONE"], "a file with CRLF line endings");
        Is(await Asked(Tool("edit_file", new { path = "a.txt", old_text = "four\n", new_text = "four" }), ("a.txt", small)), ["Only line endings or final newline changed"], "an edit of the last line break only");
        Is(await Asked(Tool("write_file", new { path = "new.txt", content = "a\u2028b\fc\rd\n" })), ["+ a\u2028b\fc\rd"], "only a line break begins a new line");

        // What is left out is said.
        var rows = await Asked(Tool("write_file", new { path = "a.txt", content = Lines(700) }));
        check(rows.Length == 401 && rows[0] == "+ line 1" && rows[399] == "+ line 400" && rows[^1] == "… 300 more changed lines", "a long file: the first lines, and how many more there are: " + rows.Length + " lines, " + rows[^1]);
        rows = await Asked(Tool("write_file", new { path = "a.txt", content = Lines(401) }));
        check(rows[^1] == "… 1 more changed line", "one more: " + rows[^1]);
        rows = await Asked(Tool("write_file", new { path = "a.txt", content = Lines(400) }));
        check(rows.Length == 400 && rows[^1] == "+ line 400", "nothing is missing, so nothing is said: " + rows[^1]);
        rows = await Asked(Tool("edit_file", new { path = "a.txt", old_text = "one\n", new_text = Lines(500) }), ("a.txt", "one\ntwo\n"));
        check(rows[0] == "- one" && rows[^1] == "… 101 more changed lines", "a long edit: " + rows[^1]);
        rows = await Asked(Tool("edit_file", new { path = "a.txt", edits = new[] { new { old_text = "one\n", new_text = Lines(300) }, new { old_text = "two\n", new_text = Lines(300, "more") } } }), ("a.txt", "one\ntwo\n"));
        check(rows[0] == "- one" && rows[^1] == "… 202 more changed lines", "several long edits: " + rows[^1]);
        rows = await Asked(Tool("write_file", new { path = "a.txt", content = Lines(300, "new") }), ("a.txt", Lines(300, "old")));
        check(rows.Length == 401 && rows[199] == "- old 200" && rows[200] == "+ new 1" && rows[^1] == "… 200 more changed lines", "a file written anew shows the beginning of the old and of the new text: " + string.Join(" | ", rows.Skip(199).Take(2).Append(rows[^1])));
        var less = CodeEditRows.Cut(rows, 40);
        check(less.Count == 41 && less[19] == "- old 20" && less[20] == "+ new 1" && less[^1] == "… 560 more changed lines", "also where there is less room: " + string.Join(" | ", less.Skip(19).Take(2).Append(less[^1])));
        less = CodeEditRows.Cut(["- 1", "- 2", "- 3", "+ one", "- 4", "+ four", "+ five", "+ six"], 7);
        Is(less, ["- 1", "- 2", "- 3", "+ one", "- 4", "+ four", "+ five", "… 1 more changed line"], "a cut in the new lines of a short change takes nothing else away");

        // Every file of a patch is named, also when there is no room left for its lines.
        var patch = "*** Begin Patch\n" + string.Concat(Enumerable.Range(1, 5).Select(file => "*** Add File: " + file + ".txt\n" + string.Concat(Lines(150).TrimEnd('\n').Split('\n').Select(line => "+" + line + "\n")))) + "*** Delete File: old.txt\n*** End Patch";
        rows = await Asked(Tool("apply_patch", new { input = patch }), ("old.txt", "old\n"));
        Is(rows.Where(row => !row.StartsWith("+ ")).ToArray(), ["Create 1.txt", "… 50 more changed lines", "Create 2.txt", "… 50 more changed lines", "Create 3.txt", "… 50 more changed lines", "Create 4.txt", "… 53 more changed lines",
            "Create 5.txt", "… 150 more changed lines", "Delete old.txt", "… 1 more changed line"], "a patch of many files");
        rows = await Asked(Tool("apply_patch", new { input = "*** Begin Patch\n*** Update File: a.txt\n-one\n+ONE\n*** Delete File: c.txt\n*** Add File: b.txt\n+bee\n*** End Patch" }), ("a.txt", small), ("c.txt", "sea\n"));
        check(rows.Length == 7 && rows.Order().SequenceEqual(new[] { "Edit a.txt", "- one", "+ ONE", "Create b.txt", "+ bee", "Delete c.txt", "- sea" }.Order()), "a small patch: " + string.Join(" | ", rows));

        // Where there is less room it is cut once more, and the numbers add up.
        string[] longer = CodeEditRows.Question(null, Lines(700)).Split('\n'), few = CodeEditRows.Question([("Edit a.txt", "one\n", Lines(3)), ("Create b.txt", null, "x\n"), ("Delete c.txt", "c\n", null)]).Split('\n');
        less = CodeEditRows.Cut(longer, 40);
        check(less.Count == 41 && less[39] == "+ line 40" && less[^1] == "… 660 more changed lines", "cut again, the numbers add up: " + less[^1]);
        check(CodeEditRows.Cut(longer, 400).SequenceEqual(longer) && CodeEditRows.Cut(longer, 500).SequenceEqual(longer), "with room for all of it nothing changes");
        Is(few, ["Edit a.txt", "- one", "+ line 1", "+ line 2", "+ line 3", "Create b.txt", "+ x", "Delete c.txt", "- c"], "the files of a patch, each with its lines");
        check(CodeEditRows.Cut(few, 4)[^1] == "… 3 more changed lines and 2 more files" && CodeEditRows.Cut(few, 7)[^1] == "… 1 more changed line and 1 more file" && CodeEditRows.Cut(few, 8)[^1] == "… 1 more changed line",
            "files that are not named are counted too: " + string.Join(" | ", new[] { 4, 7, 8 }.Select(most => CodeEditRows.Cut(few, most)[^1])));
        check(CodeEditRows.Cut(CodeEditRows.Cut(few, 4), 2)[^1] == "… 5 more changed lines and 2 more files", "and stay counted: " + CodeEditRows.Cut(CodeEditRows.Cut(few, 4), 2)[^1]);
        check(CodeEditRows.Cut(["- … 5 more changed lines", "+ … 5 more files"], 0) is ["… 2 more changed lines"], "a line of the file that reads like Mason's counts as one line");

        // Two changes far apart in a long file: what is between them did not change.
        var many = Lines(6000);
        Is(await Asked(Tool("edit_file", new { path = "big.txt", edits = new[] { new { old_text = "line 10\n", new_text = "ten\n" }, new { old_text = "line 5990\n", new_text = "nearly the end\nand one more\n" } } }), ("big.txt", many)),
            ["- line 10", "+ ten", "- line 5990", "+ nearly the end", "+ and one more"], "two changes far apart in a long file");
        var far = CodeEdits.Changes(many, many.Replace("line 10\n", "ten\n").Replace("line 5990\n", ""));
        check(far.Added == 1 && far.Removed == 2 && far.Region.Contains("10\tten\n") && far.Region.Contains("5989\tline 5989\n5990\tline 5991"), "and the count of a long file's changed lines is right: +" + far.Added + " −" + far.Removed);
        var random = new Random(7); string? wrong = null; int most = 0;
        for (int round = 0; round < 60 && wrong == null; round++)
        {
            // Lines repeat, so there are many ways to compare them. Short texts are compared in full by Diff: the counts must agree.
            bool longText = round % 6 == 0; int size = longText ? 3000 : random.Next(1, 60), kinds = longText ? 500 : random.Next(2, 12);
            var left = Enumerable.Range(0, size).Select(_ => "v" + random.Next(kinds)).ToList(); var right = left.ToList();
            for (int edits = longText ? random.Next(1, 300) : random.Next(1, 20); edits > 0; edits--)
            {
                int at = random.Next(right.Count + 1);
                if (random.Next(2) == 0) right.Insert(at, "v" + random.Next(kinds)); else if (at < right.Count) right.RemoveAt(at);
            }
            string was = string.Concat(left.Select(l => l + "\n")), now = string.Concat(right.Select(l => l + "\n"));
            if (was == now || right.Count == 0) continue;
            var diff = CodeProtocol.Diff(was, now).ToList(); int changed = diff.Count(r => r.Kind is '+' or '-');
            var pairs = CodeEditRows.Shared([.. left], [.. right], 0, left.Count, right.Count);
            if (pairs == null || pairs.Any(p => left[p.Left] != right[p.Right]) || pairs.Zip(pairs.Skip(1)).Any(p => p.First.Left >= p.Second.Left || p.First.Right >= p.Second.Right)) wrong = "pairs " + round;
            else if (left.Count + right.Count - 2 * pairs.Count != changed) wrong = "count " + round + ": " + (left.Count + right.Count - 2 * pairs.Count) + " and " + changed;
            // The rows lead from the one text to the other.
            foreach (var row in diff) if (row.Kind == '-' && left[row.Before!.Value - 1] != row.Text || row.Kind == '+' && right[row.After!.Value - 1] != row.Text) wrong ??= "text " + round;
            var kept = left.Where((_, i) => !diff.Any(r => r.Kind == '-' && r.Before == i + 1)); var stay = right.Where((_, i) => !diff.Any(r => r.Kind == '+' && r.After == i + 1));
            if (!kept.SequenceEqual(stay)) wrong ??= "rest " + round;
            most = Math.Max(most, changed);
        }
        check(wrong == null && most > 100, "changed lines lead from one text to the other, and there are as few as can be: " + (wrong ?? "up to " + most + " of them"));

        // One long line, as of a page that a program made: the part around the change shows.
        string start = string.Concat(Enumerable.Range(0, 20000).Select(i => "a" + i + ";")), end = string.Concat(Enumerable.Range(0, 20000).Select(i => "z" + i + ";"));
        rows = await Asked(Tool("edit_file", new { path = "page.js", old_text = "color=red", new_text = "color=blue" }), ("page.js", start + "color=red;" + end + "\n"));
        check(rows.Length == 2 && rows.All(r => r.Length < 1200) && rows[0].StartsWith("- … ") && rows[0].Contains(";color=red;z0;") && rows[1].StartsWith("+ … ") && rows[1].Contains(";color=blue;z0;"), "a change in a very long line shows: " + string.Join(" | ", rows.Select(r => r.Length > 120 ? r[..120] + "~" : r)));
        check(Whole(rows[0]) == start.Length + end.Length + 10 && Whole(rows[1]) == start.Length + end.Length + 11, "and how much of the line is left out: " + rows[0][^40..]);
        static int Whole(string row)
        {
            var match = System.Text.RegularExpressions.Regex.Match(row, "^[-+] (?:… (\\d+) characters … )?(.*?)(?: … (\\d+) more characters)?$");
            return (match.Groups[1].Success ? int.Parse(match.Groups[1].Value) : 0) + match.Groups[2].Length + (match.Groups[3].Success ? int.Parse(match.Groups[3].Value) : 0);
        }
        rows = await Asked(Tool("write_file", new { path = "one.txt", content = string.Concat(Enumerable.Repeat("🐻", 900)) }));
        check(rows.Length == 1 && Whole(rows[0]) == 1800 && !rows[0].Where((c, i) => char.IsHighSurrogate(c) && (i + 1 == rows[0].Length || !char.IsLowSurrogate(rows[0][i + 1]))).Any(), "a new long line shows its beginning, and no picture is cut in two: " + rows[0][^30..]);
    }
}

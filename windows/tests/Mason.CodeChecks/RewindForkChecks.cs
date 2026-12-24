using System.Text.Json;
using Mason;
using Mason.Code;
using static UndoCommitChecks;

/// <summary>docs/design/review-fixes.md §2 on Windows: "Rewind to here" and a fork that also returns the files go back request
/// by request. What the user did between two requests stays, and is named. Every run goes through the real engine.</summary>
static class RewindForkChecks
{
    static CodeAction Tool(string name, object args) => new("", name, JsonSerializer.SerializeToElement(args));
    static CodeAction Shell(string line) => Tool("run_command", new { executable = Path.Combine(Environment.SystemDirectory, "cmd.exe"), arguments = new[] { "/d", "/c", line }, directory = "." });
    static CodeAction Git(params string[] args) => Tool("run_command", new { executable = "git", arguments = args, directory = "." });
    static CodeAction[] Edit(string path, string old, string text) => [Tool("read_file", new { path }), Tool("edit_file", new { path, old_text = old, new_text = text })];
    static CodeAction Make(string path, string content) => Tool("write_file", new { path, content });

    static string Differences(SortedDictionary<string, string> wanted, SortedDictionary<string, string> found) =>
        string.Join(", ", wanted.Keys.Union(found.Keys).Order(StringComparer.Ordinal).Where(k => wanted.GetValueOrDefault(k) != found.GetValueOrDefault(k))
            .Select(k => k + (found.ContainsKey(k) ? wanted.ContainsKey(k) ? " has other content: " + found[k].ReplaceLineEndings("|") : " is there" : " is gone")));

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "rewind-fork-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "sessions"), Path.Combine(root, "profile"));

        // Two requests, and the user at work before, between and after them.
        foreach (var where in new[] { "without Git", "with Git", "with Git, and each request commits" })
        foreach (var fork in new[] { true, false })
        {
            bool git = where != "without Git", commits = where.EndsWith("commits");
            string name = (fork ? "Fork with the files, " : "Rewind, ") + where;
            var p = new Project(store, root, (fork ? "fork" : "rewind") + (git ? "-git" : "") + (commits ? "-commits" : ""), git);
            p.Write("a.txt", "first\nlast\n"); p.Write("b.txt", "bee\n"); p.Write("c.txt", "sea\n"); p.Write("d.txt", "dee\n"); if (git) p.Commit("start");
            CodeAction[] commit = commits ? [Git("add", "-A"), Git("commit", "-q", "-m", "by the model")] : [];
            await p.Do("Request one", null, [.. Edit("a.txt", "first", "first by Mason"), Make("one.txt", "one\n"), Shell("echo changed> d.txt"), .. commit]);
            var first = p.Request.Id;
            p.Write("a.txt", p.Read("a.txt") + "mine\n"); p.Write("notes.txt", "my notes\n"); p.Write("draft.txt", "my draft\n"); p.Write("d.txt", "my own dee\n");
            await p.Do("Request two", null, [.. Edit("a.txt", "last", "last by Mason"), .. Edit("draft.txt", "draft", "draft, corrected"), Make("two.txt", "two\n"), Shell("echo changed> c.txt"), .. commit]);
            p.Write("b.txt", "my bee\n"); p.Write("later.txt", "my later file\n");
            var after = p.Files();
            var wanted = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["a.txt"] = "first by Mason\nlast\nmine\n", ["b.txt"] = "my bee\n", ["c.txt"] = "sea\n", ["d.txt"] = "my own dee\n",
                ["draft.txt"] = "my draft\n", ["later.txt"] = "my later file\n", ["notes.txt"] = "my notes\n"
            };
            string log = git ? p.Run("log", "--all", "--format=%H") : "", said; string[] named;
            if (fork)
            {
                var (made, files) = CodeSessionTransfer.Fork(store, p.Session, first, restoreFiles: true);
                (said, named) = (made.Detail, files!.Conflicts);
                check(said == "Forked before “Request one”. Edit the request and send it. Files put back: 5; changed since and left alone: a.txt, d.txt.", name + ": the new session says what went back and names what stayed: " + said);
                check(made.Turns.Count == 0 && made.Messages.Count == 0 && made.Draft == "Request one", name + ": the new session begins before the request");
            }
            else
            {
                var plan = CodeTurnRewind.Plan(store, p.Session, first);
                string listed = string.Join(", ", plan.Files.Select(f => f.Path + (f.Conflict ? " " + f.Left : " −" + f.Removed + " +" + f.Added)));
                // The second request's part of a.txt goes back, the first one's stays under the user's line.
                check(listed == "a.txt −1 +1, c.txt −1 +1, d.txt changed since, left alone, draft.txt −1 +1, one.txt −1 +0, two.txt −1 +0" && plan.BothDetail == "Undo 5 files and remove 2 replies",
                    name + ": the question shows what goes back and names what stays: " + listed + " · " + plan.BothDetail);
                var done = CodeTurnRewind.Apply(store, p.Session, first, RewindScope.Files);
                (said, named) = (done.Summary, done.Files!.Conflicts);
                check(said == "Rewound to before “Request one” · 5 files put back. Left as they are because they changed since: a.txt, d.txt.", name + ": the summary counts the one and names the other: " + said);
            }
            check(Differences(wanted, p.Files()) == "", name + ": the requests' changes go back and the user's work stays: " + Differences(wanted, p.Files()));
            check(!git || p.Run("log", "--all", "--format=%H") == log, name + ": the commits stay");
            // The files are this session's too, so it can bring them back.
            check(p.Session.Turns.Where(t => t.Role == "user").All(t => t.Undone), name + ": the requests read as undone");
            foreach (var request in new[] { "Request one", "Request two" })
            {
                var turn = CodeRewind.LatestRedoable(p.Session);
                check(turn?.Text == request, name + ": Redo brings back " + request + " next: " + turn?.Text);
                if (turn != null) CodeRewind.Redo(store, p.Session, turn.Id);
            }
            check(Differences(after, p.Files()) == "", name + ": Redo brings all of it again: " + Differences(after, p.Files()));
        }

        // A file that is where the first request found it needs nothing, whoever put it there.
        var back = new Project(store, root, "put-back-by-hand", git: false);
        back.Write("a.txt", "zero\n"); back.Write("b.txt", "bee\n");
        await back.Do("Request one", null, [.. Edit("a.txt", "zero", "one"), Make("made.txt", "made\n")]); var began = back.Request.Id;
        File.Delete(back.At("made.txt"));
        await back.Do("Request two", null, [.. Edit("a.txt", "one", "two"), .. Edit("b.txt", "bee", "boo")]);
        back.Write("a.txt", "zero\n");
        var way = CodeTurnRewind.Plan(store, back.Session, began); var went = CodeTurnRewind.Apply(store, back.Session, began, RewindScope.Files);
        check(way.Files.Select(f => f.Path + f.Conflict).SequenceEqual(["b.txtFalse"]) && went.Files is { Restored: 1, Created: 0, Deleted: 0, Conflicts.Length: 0 } && back.Read("a.txt") == "zero\n" && back.Read("b.txt") == "bee\n" && back.Read("made.txt") == "<none>",
            "a file you put back yourself is neither written nor named: " + string.Join(", ", way.Files.Select(f => f.Path + " " + f.Conflict)) + " · " + went.Summary);

        // One request was undone before: its files are not touched again, and the ones around it go back.
        var skipped = new Project(store, root, "one-undone", git: false); skipped.Write("a.txt", "zero\n");
        await skipped.Do("Request one", null, Edit("a.txt", "zero", "one")); began = skipped.Request.Id;
        await skipped.Do("Request two", null, [.. Edit("a.txt", "one", "two"), Make("two.txt", "two\n")]);
        CodeRewind.Undo(store, skipped.Session, skipped.Request.Id); skipped.Write("two.txt", "my own two\n");
        await skipped.Do("Request three", null, Edit("a.txt", "one", "three"));
        went = CodeTurnRewind.Apply(store, skipped.Session, began, RewindScope.Files);
        check(skipped.Read("a.txt") == "zero\n" && skipped.Read("two.txt") == "my own two\n" && went.Files!.Conflicts.Length == 0, "a request undone before is not undone again: " + skipped.Read("a.txt") + " · " + went.Summary);

        // Mason was stopped in the middle of the second request, so it has no snapshots of its own.
        foreach (var git in new[] { false, true })
        {
            string name = "a request Mason was stopped in, " + (git ? "with" : "without") + " Git";
            var p = new Project(store, root, "stopped" + (git ? "-git" : ""), git); p.Write("a.txt", "zero\n"); p.Write("b.txt", "bee\n"); if (git) p.Commit("start");
            await p.Do("Request one", null, Edit("a.txt", "zero", "one")); began = p.Request.Id;
            await p.Do("Request two", null, [.. Edit("a.txt", "one", "two"), .. Edit("b.txt", "bee", "boo"), Shell("echo made> made.txt")]);
            p.Request.SnapshotBefore = p.Request.SnapshotAfter = null;
            await p.Do("Request three", null, Edit("a.txt", "two", "three"));
            went = CodeTurnRewind.Apply(store, p.Session, began, RewindScope.Files);
            check(p.Read("a.txt") == "zero\n" && p.Read("b.txt") == "bee\n" && p.Read("made.txt").StartsWith("made") && went.Files!.Conflicts.SequenceEqual(["made.txt"]),
                name + ": its edits go back, and what else changed is named: " + p.Read("a.txt").Trim() + " · " + went.Summary);
        }

        // A page the user went on typing in, and then changed in the Design tab. Nothing that goes back passes what they typed.
        foreach (bool stopped in new[] { false, true })
        foreach (bool made in new[] { false, true })
        {
            string name = "A page " + (made ? "the run made" : "that was there before") + (stopped ? ", of a request Mason was stopped in" : "") + ", typed in and changed in the Design tab";
            string drawn = "<h1>Hello</h1>\n", typed = drawn + "<p>mine</p>\n", tab = typed.Replace("Hello", "Welcome");
            var p = new Project(store, root, "design-tab" + (stopped ? "-stopped" : "") + (made ? "-made" : ""), git: false); p.Write("b.txt", "bee\n"); if (!made) p.Write("page.html", "<h1>Hi</h1>\n");
            await p.Do("Request one", null, [.. made ? [Make("page.html", drawn)] : Edit("page.html", "Hi", "Hello"), .. Edit("b.txt", "bee", "boo")]); began = p.Request.Id;
            if (stopped) p.Request.SnapshotAfter = null;
            p.Write("page.html", tab); CodeDesign.Record(store, p.Session, "page.html", typed, tab, "Changed text in page.html");
            await p.Do("Request two", null, Edit("page.html", "mine", "mine, by Mason")); CodeRewind.Undo(store, p.Session, p.Request.Id);
            check(p.Read("page.html") == tab, name + ": undoing the next request leaves both: " + p.Read("page.html").ReplaceLineEndings("|"));
            went = CodeTurnRewind.Apply(store, p.Session, began, RewindScope.Files);
            check(p.Read("page.html") == (stopped ? typed : tab) && p.Read("b.txt") == "bee\n" && went.Files!.Conflicts.SequenceEqual(stopped ? [] : ["page.html"]),
                name + ": a rewind doesn't go past what was typed: " + p.Read("page.html").ReplaceLineEndings("|") + " · " + went.Summary);
        }

        // A request that moved to a very different branch: Mason keeps only the names of so many versions, and Git has them.
        var wide = new Project(store, root, "wide-branch");
        for (int i = 0; i < 260; i++) wide.Write($"src/{i}.txt", "main " + i + "\n");
        wide.Commit("start"); wide.Run("switch", "-q", "-c", "other");
        for (int i = 0; i < 260; i++) wide.Write($"src/{i}.txt", "other " + i + "\n");
        wide.Commit("other"); wide.Run("switch", "-q", "main");
        var start = wide.Files();
        await wide.Do("Request one", null, Git("switch", "-q", "other")); began = wide.Request.Id;
        await wide.Do("Request two", null, Edit("src/7.txt", "other 7", "seven"));
        went = CodeTurnRewind.Apply(store, wide.Session, began, RewindScope.Files);
        check(Differences(start, wide.Files()) == "" && went.Files is { Restored: 260, Conflicts.Length: 0, NotPutBack.Length: 0 }, "over a change of branch with many files, all of them go back: " + went.Files + " " + Differences(start, wide.Files()));

        // The list of changed files follows: what is back is undone, and what stays keeps its row.
        var rows = new Project(store, root, "rows", git: false); rows.Write("a.txt", "zero\n"); rows.Write("b.txt", "bee\n");
        await rows.Do("Request one", null, Edit("a.txt", "zero", "one")); await rows.Do("Request two", null, [.. Edit("b.txt", "bee", "boo"), Shell("del a.txt")]);
        began = rows.Request.Id; CodeTurnRewind.Apply(store, rows.Session, began, RewindScope.Files);
        string shown = string.Join(", ", CodeChangeDecisions.Listed(rows.Session).Select(c => c.Path + " " + (c.Restored ? "undone" : "changed")));
        check(shown == "a.txt changed, b.txt undone", "the list of changed files follows a rewind: " + shown);

        // A question of the model's leaves with the request it was asked in, so a number typed next answers nothing.
        var asks = new Project(store, root, "asks", git: false); asks.Write("a.txt", "zero\n");
        await asks.Do("Request one", null, Edit("a.txt", "zero", "one"));
        asks.Session.Ask = new CodeAsk { Text = "Which colour?", Options = ["Red", "Blue"] };
        CodeTurnRewind.Apply(store, asks.Session, asks.Request.Id, RewindScope.Files);
        bool open = CodeAsks.Pick(asks.Session.Ask, "2") != null;
        CodeTurnRewind.Apply(store, asks.Session, asks.Request.Id, RewindScope.Conversation);
        check(open && asks.Session.Turns.Count == 0 && asks.Session.Ask == null && store.Find(asks.Session.Id)?.Ask == null, "a question leaves with its request when the conversation is rewound, and stays when only the files are");

        // Asked for the files of a message without an undo point, a fork says so.
        var none = new Project(store, root, "no-undo-point", git: false); none.Write("a.txt", "zero\n");
        await none.Do("Request one", null, Edit("a.txt", "zero", "one")); none.Request.SnapshotBefore = null;
        var (plainFork, plainFiles) = CodeSessionTransfer.Fork(store, none.Session, none.Request.Id, restoreFiles: true);
        check(plainFiles == null && none.Read("a.txt") == "one\n" && plainFork.Detail.EndsWith("The files stay as they are: Mason kept no undo point for this message."), "a fork whose files can't go back says so: " + plainFork.Detail);
    }
}

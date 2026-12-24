using System.Text;
using System.Text.Json;
using Mason;
using Mason.Code;
using static UndoCommitChecks;

/// <summary>docs/design/review-fixes.md §2 on Windows: in the list of changed files a file's change begins at the version the user
/// last edited. "Undo file" goes back to that version, never past it. Every run goes through the real engine.</summary>
static class UndoFileChecks
{
    static CodeAction Tool(string name, object args) => new("", name, JsonSerializer.SerializeToElement(args));
    static CodeAction Shell(string line) => Tool("run_command", new { executable = Path.Combine(Environment.SystemDirectory, "cmd.exe"), arguments = new[] { "/d", "/c", line }, directory = "." });
    static CodeAction See(string path) => Tool("read_file", new { path });
    static CodeAction Edit(string path, string old, string text) => Tool("edit_file", new { path, old_text = old, new_text = text });
    static CodeAction Make(string path, string content) => Tool("write_file", new { path, content });
    static CodeAction Patch(params string[] lines) => Tool("apply_patch", new { input = "*** Begin Patch\n" + string.Join("\n", lines) + "\n*** End Patch" });
    static readonly CodeAction Finish = new("Done with that.", null, default);

    /// <summary>What the model does next, and in between what the user does meanwhile.</summary>
    sealed class Script(object[] steps) : ICodeModel
    {
        int step;
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct)
        {
            for (; step < steps.Length && steps[step] is Action user; step++) user();
            return Task.FromResult(step < steps.Length ? (CodeAction)steps[step++] : Finish);
        }
    }

    static async Task Do(Project p, string request, params object[] steps)
    {
        int first = p.Session.Activities.Count;
        await new CodeEngine(p.Store, new Script(steps), (_, _) => Task.FromResult(true), () => { }).Run(p.Session, request, default);
        var bad = p.Session.Activities.Skip(first).FirstOrDefault(a => a.State != "Completed" || a.ExitCode is > 0);
        if (p.Session.State != "Completed" || bad != null) throw new Exception("The scripted run did not go as written: " + p.Session.State + " · " + p.Session.Detail + " · " + bad?.Tool + " " + bad?.Arguments + " " + bad?.Result);
    }

    static string Rows(CodeSession session) => string.Join(", ", CodeChangeDecisions.Listed(session).Select(c => c.Path + (c.Restored ? " undone" : c.Decision == null ? "" : " " + c.Decision)));
    static string Undo(Project p, string path)
    {
        try { return CodeChangeDecisions.Undo(p.Store, p.Session, path); }
        catch (Exception e) when (e is IOException or InvalidOperationException) { return e.Message; }
    }

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "undo-file-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "sessions"), Path.Combine(root, "profile"));

        // The user writes between two requests, then Mason changes the same file again.
        foreach (var (name, second) in new (string, object[])[]
        {
            ("edit_file", [See("a.txt"), Edit("a.txt", "last", "last by Mason")]),
            ("write_file", [See("a.txt"), Make("a.txt", "all of it by Mason\n")]),
            ("apply_patch", [See("a.txt"), Patch("*** Update File: a.txt", "@@", "-last", "+last by Mason", " mine")]),
            ("apply_patch that removes it", [See("a.txt"), Patch("*** Delete File: a.txt")]),
            ("apply_patch that moves it", [See("a.txt"), Patch("*** Update File: a.txt", "*** Move to: b.txt")])
        })
        {
            var p = new Project(store, root, "second-" + name.Replace(' ', '-'));
            p.Write("a.txt", "first\nlast\n"); p.Commit("start");
            await Do(p, "Request one", See("a.txt"), Edit("a.txt", "first", "first by Mason"));
            string mine = p.Read("a.txt") + "mine\n"; p.Write("a.txt", mine);
            await Do(p, "Request two", second);
            bool moves = name.EndsWith(" moves it");
            check(Rows(p.Session) == (moves ? "b.txt, a.txt" : "a.txt"), name + ": one open row for the file: " + Rows(p.Session));
            string said = Undo(p, "a.txt");
            check(p.Read("a.txt") == mine, name + ": Undo file goes back to the user's version: " + said + " · " + p.Read("a.txt").ReplaceLineEndings("|"));
            check(Rows(p.Session) == (moves ? "b.txt, a.txt undone" : "a.txt undone") && Undo(p, "a.txt").Contains("no open change"), name + ": and there is nothing before it to undo: " + Rows(p.Session));
        }

        {
            // Everything together is still undone request by request, and the list follows.
            var p = new Project(store, root, "undo-redo");
            p.Write("a.txt", "first\nlast\n"); p.Write("b.txt", "bee\n"); p.Commit("start");
            await Do(p, "Request one", See("a.txt"), Edit("a.txt", "first", "first by Mason"), See("b.txt"), Edit("b.txt", "bee", "bee by Mason"), Make("new.txt", "new\n"));
            string mine = p.Read("a.txt") + "mine\n", bee = p.Read("b.txt") + "my line\n"; p.Write("a.txt", mine); p.Write("b.txt", bee);
            await Do(p, "Request two", See("a.txt"), Edit("a.txt", "last", "last by Mason"));
            string done = p.Read("a.txt");
            check(CodeChangeDecisions.Tally(p.Session) == "3 to go. Nothing is final until you commit.", "the tally counts each file once: " + CodeChangeDecisions.Tally(p.Session));
            check(CodeChangeDecisions.Size(p.Session) is (3, _, _), "so does the size: " + CodeChangeDecisions.Size(p.Session));
            CodeRewind.Undo(store, p.Session, p.Request.Id);
            check(p.Read("a.txt") == mine && Rows(p.Session) == "b.txt, new.txt, a.txt undone", "Undo of the request leaves the user's version, and the list says so: " + Rows(p.Session));
            check(Undo(p, "b.txt").Contains("changed after Mason's edit") && p.Read("b.txt") == bee, "a file the user changed since is not taken for Mason's by that Undo");
            CodeRewind.Redo(store, p.Session, CodeRewind.LatestRedoable(p.Session)!.Id);
            check(p.Read("a.txt") == done && Rows(p.Session) == "b.txt, new.txt, a.txt", "Redo opens the change again: " + Rows(p.Session));
            check(Undo(p, "a.txt").StartsWith("Put a.txt back") && p.Read("a.txt") == mine, "and Undo file still ends at the user's version: " + p.Read("a.txt").ReplaceLineEndings("|"));
        }

        {
            // A restart between the requests, with a file Mason's own command left at another version, and one the user changed.
            string mine; Guid id; Project p;
            CodeStore Open() => new(Path.Combine(root, "restart-sessions"), Path.Combine(root, "restart-profile"));
            using (var before = Open())
            {
                p = new Project(before, root, "restart"); id = p.Session.Id;
                p.Write("a.txt", "first\nlast\n"); p.Write("b.txt", "bee\n"); p.Commit("start");
                await Do(p, "Request one", See("a.txt"), Edit("a.txt", "first", "first by Mason"), Shell("echo formatted>> a.txt"), See("b.txt"), Edit("b.txt", "bee", "bee by Mason"));
                mine = p.Read("b.txt") + "mine\n"; p.Write("b.txt", mine);
            }
            using var after = Open(); var session = after.Find(id)!;
            await new CodeEngine(after, new Script([See("a.txt"), Edit("a.txt", "last", "last by Mason"), See("b.txt"), Edit("b.txt", "bee", "a bee")]), (_, _) => Task.FromResult(true), () => { }).Run(session, "Request two", default);
            check(session.State == "Completed" && Rows(session) == "a.txt, b.txt", "after a restart each file has one open row: " + session.State + " · " + Rows(session));
            foreach (var path in new[] { "a.txt", "b.txt" }) if (session.Changes.Any(c => c.Path == path && !c.Restored)) CodeChangeDecisions.Undo(after, session, path);
            check(p.Read("a.txt") == "first\nlast\n" && p.Read("b.txt") == mine, "and Undo file goes back to where each change began: " + p.Read("a.txt").ReplaceLineEndings("|") + " · " + p.Read("b.txt").ReplaceLineEndings("|"));
        }

        {
            // Two requests with nothing of the user's in between stay one change, from the first version to the last.
            var p = new Project(store, root, "one-change", git: false);
            p.Write("a.txt", "first\nlast\n");
            await Do(p, "Request one", See("a.txt"), Edit("a.txt", "first", "first by Mason"));
            string between = p.Read("a.txt");
            await Do(p, "Request two", See("a.txt"), Edit("a.txt", "last", "last by Mason"));
            string both = p.Read("a.txt");
            CodeRewind.Undo(store, p.Session, p.Request.Id);
            check(p.Read("a.txt") == between && Rows(p.Session) == "a.txt" && p.Session.Changes.Single().After == between, "after Undo of the second request the change shows what the first left");
            CodeRewind.Undo(store, p.Session, p.Session.Turns.First(t => t.Role == "user").Id);
            check(Rows(p.Session) == "a.txt undone", "after Undo of both it is undone: " + Rows(p.Session));
            foreach (var _ in new[] { 1, 2 }) if (CodeRewind.LatestRedoable(p.Session) is { } turn) CodeRewind.Redo(store, p.Session, turn.Id);
            check(p.Read("a.txt") == both && Rows(p.Session) == "a.txt" && p.Session.Changes.Single().After == both, "Redo of both opens it again, with both: " + Rows(p.Session));
            check(Undo(p, "a.txt").StartsWith("Put") && p.Read("a.txt") == "first\nlast\n", "Undo file goes back to before both: " + p.Read("a.txt").ReplaceLineEndings("|"));
        }

        {
            // A command of Mason's between two edits is Mason's work, in one request and across two.
            var p = new Project(store, root, "own-command");
            p.Write("a.txt", "first\nlast\n"); p.Commit("start");
            await Do(p, "Request one", See("a.txt"), Edit("a.txt", "first", "first by Mason"), Shell("echo formatted>> a.txt"), See("a.txt"), Edit("a.txt", "last", "last by Mason"), Shell("echo again>> a.txt"));
            await Do(p, "Request two", See("a.txt"), Edit("a.txt", "again", "again and again"));
            check(p.Session.Changes.Count == 1, "a formatter between two edits begins no new change: " + p.Session.Changes.Count);
            check(Undo(p, "a.txt").StartsWith("Put") && p.Read("a.txt") == "first\nlast\n", "so Undo file goes back to before the first: " + p.Read("a.txt").ReplaceLineEndings("|"));
        }

        {
            // So is what a hook does to a file after an edit.
            var p = new Project(store, root, "own-hook");
            p.Write("a.txt", "first\nlast\n"); p.Write(".mason/hooks.json", """{"hooks":{"PostToolUse":[{"matcher":"edit_file","hooks":[{"type":"command","command":"echo formatted>> a.txt"}]}]}}"""); p.Commit("start");
            CodeTrust.Trust(store.SettingsRoot, p.Root);
            await Do(p, "Request one", See("a.txt"), Edit("a.txt", "first", "first by Mason"), See("a.txt"), Edit("a.txt", "last", "last by Mason"));
            check(p.Read("a.txt").Split("formatted").Length == 3 && p.Session.Changes.Count == 1 && p.Session.Changes[0].Before == "first\nlast\n", "a hook that changes the file after each edit begins no new change: " + p.Session.Changes.Count + " " + p.Read("a.txt").ReplaceLineEndings("|"));
        }

        {
            // The user's version is one a command of Mason's found and changed before the edit.
            var p = new Project(store, root, "command-first");
            p.Write("a.txt", "first\nlast\n"); p.Commit("start");
            await Do(p, "Request one", See("a.txt"), Edit("a.txt", "first", "first by Mason"));
            string mine = p.Read("a.txt") + "mine\n"; p.Write("a.txt", mine);
            await Do(p, "Request two", Shell("echo formatted>> a.txt"), See("a.txt"), Edit("a.txt", "last", "last by Mason"));
            check(Undo(p, "a.txt").StartsWith("Put") && p.Read("a.txt") == mine, "a command between the user's version and the edit: back to the user's version: " + p.Read("a.txt").ReplaceLineEndings("|"));
        }

        {
            // The user is at the file while Mason works on another one.
            var p = new Project(store, root, "meanwhile"); string mine = "";
            p.Write("a.txt", "first\nlast\n"); p.Commit("start");
            await Do(p, "Request one", See("a.txt"), Edit("a.txt", "first", "first by Mason"), () => { mine = p.Read("a.txt") + "mine\n"; p.Write("a.txt", mine); },
                Make("b.txt", "bee\n"), See("a.txt"), Edit("a.txt", "last", "last by Mason"));
            check(Undo(p, "a.txt").StartsWith("Put") && p.Read("a.txt") == mine, "written during a request: back to the user's version: " + p.Read("a.txt").ReplaceLineEndings("|"));
            check(p.Session.Turns.First(t => t.Role == "user").Edits.Select(e => e.Path).SequenceEqual(["a.txt", "b.txt"]), "the request notes each file once");
        }

        {
            // The user removed the file, or put another one in its place, or keeps a byte order mark and mixed line endings.
            var p = new Project(store, root, "shapes");
            p.Write("a.txt", "first\n"); p.Commit("start");
            await Do(p, "Request one", See("a.txt"), Edit("a.txt", "first", "first by Mason"), Make("made.txt", "made\n"));
            File.Delete(p.At("a.txt")); var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes("mine\r\nmixed\nlast")).ToArray(); File.WriteAllBytes(p.At("made.txt"), bytes);
            await Do(p, "Request two", Make("a.txt", "again by Mason\n"), See("made.txt"), Edit("made.txt", "mixed", "mixed by Mason"));
            string said = Undo(p, "a.txt");
            check(!File.Exists(p.At("a.txt")) && said == "Removed a.txt, which Mason created.", "a file the user had removed is gone again: " + said);
            Undo(p, "made.txt");
            check(File.Exists(p.At("made.txt")) && File.ReadAllBytes(p.At("made.txt")).SequenceEqual(bytes), "the user's file comes back byte for byte, with its mark and line endings");
        }

        {
            // A helper's work is Mason's too, and it leaves the user's version alone in the same way.
            var p = new Project(store, root, "helper");
            p.Write("a.txt", "first\nlast\n"); p.Write("b.txt", "bee\n"); p.Commit("start");
            await Do(p, "Request one", See("a.txt"), Edit("a.txt", "first", "first by Mason"), See("b.txt"), Edit("b.txt", "bee", "bee by Mason"));
            string mine = p.Read("a.txt") + "mine\n"; p.Write("a.txt", mine);
            await Do(p, "Request two", Tool("delegate_task", new { task = "Change both files.", files = new[] { "a.txt", "b.txt" } }),
                See("a.txt"), Edit("a.txt", "last", "last by a helper"), Shell("echo formatted>> b.txt"), See("b.txt"), Edit("b.txt", "bee by Mason", "bee by a helper"), Shell("echo again>> b.txt"), Finish,
                See("b.txt"), Edit("b.txt", "again", "again and again"));
            check(Rows(p.Session) == "b.txt, a.txt", "after a helper each file has one open row: " + Rows(p.Session));
            check(Undo(p, "a.txt").StartsWith("Put") && p.Read("a.txt") == mine, "a helper's edit goes back to the user's version: " + p.Read("a.txt").ReplaceLineEndings("|"));
            check(Undo(p, "b.txt").StartsWith("Put") && p.Read("b.txt") == "bee\n", "and what Mason, the helper and its commands did goes back to before all of it: " + p.Read("b.txt").ReplaceLineEndings("|"));
        }

        {
            // A change in the Design tab is the user's own, made through Mason: it can be undone, and Mason's next edit begins after it.
            var p = new Project(store, root, "design");
            string start = "<h1>Hello</h1>\n<p>text</p>\n", mine = "<h1>Hello there</h1>\n<p>text</p>\n";
            p.Write("page.html", start); p.Commit("start");
            await Do(p, "Request one", See("page.html"));
            p.Write("page.html", mine); CodeDesign.Record(store, p.Session, "page.html", start, mine, "Changed text in page.html");
            await Do(p, "Request two", See("page.html"), Edit("page.html", "text", "text by Mason"));
            check(Rows(p.Session) == "page.html" && Undo(p, "page.html").StartsWith("Put") && p.Read("page.html") == mine, "after a change in the Design tab: back to that version: " + p.Read("page.html").ReplaceLineEndings("|"));
            // Two of them in a row are one change, and one after an edit outside Mason begins there.
            string two = mine.Replace("text", "more text"); p.Write("page.html", two); CodeDesign.Record(store, p.Session, "page.html", mine, two, "Changed text in page.html");
            string three = two.Replace("Hello", "Hi"); p.Write("page.html", three); CodeDesign.Record(store, p.Session, "page.html", two, three, "Changed text in page.html");
            check(Undo(p, "page.html").StartsWith("Put") && p.Read("page.html") == mine, "two changes in the Design tab go back together: " + p.Read("page.html").ReplaceLineEndings("|"));
            p.Write("page.html", two); CodeDesign.Record(store, p.Session, "page.html", mine, two, "Changed text in page.html");
            string outside = two + "<footer>mine</footer>\n", four = outside.Replace("Hello", "Hi"); p.Write("page.html", outside); p.Write("page.html", four); CodeDesign.Record(store, p.Session, "page.html", outside, four, "Changed text in page.html");
            check(Undo(p, "page.html").StartsWith("Put") && p.Read("page.html") == outside, "one after an edit outside Mason goes back to that edit: " + p.Read("page.html").ReplaceLineEndings("|"));
        }
    }
}

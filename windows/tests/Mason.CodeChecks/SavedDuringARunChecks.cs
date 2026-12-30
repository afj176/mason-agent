using System.Text;
using Mason.Code;
using static ScriptedRun;
using static UndoCommitChecks;

/// <summary>docs/design/review-fixes.md §2 on Windows: the user saves a file while a run works. The run's change of it begins at that
/// version, so Undo, Rewind and "Undo all" go back to it, never past it, and say so. Every run goes through the real engine.</summary>
static class SavedDuringARunChecks
{
    const string Said = "a.txt went back to the version you saved during the run.";
    static byte[] Raw(string text, bool mark = false) => [.. mark ? Encoding.UTF8.GetPreamble() : [], .. Encoding.UTF8.GetBytes(text)];
    static string Show(byte[]? bytes) => bytes == null ? "<none>" : Line(Encoding.UTF8.GetString(bytes));
    static byte[]? At(string root, string path) => File.Exists(Path.Combine(root, path)) ? File.ReadAllBytes(Path.Combine(root, path)) : null;
    static bool Same(byte[]? one, byte[]? other) => one == null || other == null ? one == other : one.AsSpan().SequenceEqual(other);
    static string Files(Project p) => string.Join(", ", p.Files().Where(f => !f.Key.StartsWith(".mason/")).Select(f => f.Key + " " + Line(f.Value)));
    static string UndoAll(Project p) => CodeChangeDecisions.UndoAll(p.Store, p.Session, CodeChangeDecisions.Listed(p.Session).Where(c => !c.Restored && c.Decision == null).ToArray());
    /// <summary>Waits until the clock of the files has moved on. A version with as many bytes as Mason's differs from it only in time, and
    /// nobody saves in the same millisecond as Mason.</summary>
    static void Later(string path) { while (DateTime.UtcNow <= File.GetLastWriteTimeUtc(path).AddMilliseconds(20)) Thread.Sleep(1); }
    static SnapshotRestore Undo(Project p) => CodeRewind.Undo(p.Store, p.Session, p.Request.Id);

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "saved-during-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(root);
        CodeStore Open() => new(Path.Combine(root, "sessions"), Path.Combine(root, "profile"));
        var helper = ScriptedRun.Tool("delegate_task", new { task = "Change it.", files = new[] { "a.txt" } });

        // Every way Mason changes a file, after the user saved it, and every way back, with Mason started again in between.
        byte[] mine = Raw("ONE\r\ntwo\nmine\r\n", mark: true);
        var ways = new (string Name, CodeAction Step, int Added, int Removed)[]
        {
            ("edit_file", Edit("a.txt", "two", "TWO"), 1, 1), ("write_file", Make("a.txt", "all of it by Mason\n"), 3, 1),
            ("apply_patch", Patch("*** Update File: a.txt", "@@", "-two", "+TWO"), 1, 1), ("a command that appends", Shell("echo more>> a.txt"), 0, 1),
            ("a command that deletes it", Shell("del a.txt"), 3, 0)
        };
        var runs = new List<(string Name, string Root, Guid Id, byte[]? Left, int Added, int Removed)>();
        using (var first = Open())
            foreach (var git in new[] { false, true })
                foreach (var (way, step, added, removed) in ways)
                {
                    var p = new Project(first, root, way.Replace(' ', '-') + (git ? "-git" : ""), git); p.Write("a.txt", "one\ntwo\n"); if (git) p.Commit("start");
                    await Do(p, "Change it", See("a.txt"), Edit("a.txt", "one", "ONE"), () => File.WriteAllBytes(p.At("a.txt"), mine), See("a.txt"), step);
                    runs.Add((way + (git ? ", with Git" : ", without Git"), p.Root, p.Session.Id, At(p.Root, "a.txt"), added, removed));
                }
        using var store = Open();
        foreach (var (name, folder, id, left, added, removed) in runs)
        {
            var session = store.Find(id)!; var request = session.Turns.First(t => t.Role == "user").Id;
            void Back(string way, string said, string wanted) => check(Same(At(folder, "a.txt"), mine) && said == wanted, $"{name}: {way} goes back to the user's version, byte for byte, and says so: {Show(At(folder, "a.txt"))} · {said}");
            void Again(string way)
            {
                var went = CodeRewind.Redo(store, session, request);
                check(Same(At(folder, "a.txt"), left) && went is { Saved.Length: 0, Conflicts.Length: 0 } && !session.Detail.Contains("went back"), $"{name}: Redo after {way} brings what the run left: {Show(At(folder, "a.txt"))} · {session.Detail}");
            }
            for (int time = 0; time < 2; time++)
            {
                var went = CodeRewind.Undo(store, session, request);
                Back("Undo run", session.Detail, $"Undid “Change it”: {(left == null ? "0 restored, 1 recreated" : "1 restored, 0 recreated")}, 0 removed. " + Said);
                Again("Undo run");
            }
            var plan = CodeTurnRewind.Plan(store, session, request);
            check(plan.Files is [{ Path: "a.txt", Conflict: false } file] && (file.Added, file.Removed) == (added, removed), $"{name}: the question before a rewind counts the lines that go back: " + string.Join(", ", plan.Files.Select(f => f.Path + " −" + f.Removed + " +" + f.Added + (f.Conflict ? " " + f.Left : ""))));
            Back("Rewind", CodeTurnRewind.Apply(store, session, request, RewindScope.Files).Summary, "Rewound to before “Change it” · 1 file put back. " + Said); Again("Rewind");
            Back("a fork with the files", CodeSessionTransfer.Fork(store, session, request, restoreFiles: true).Session.Detail, "Forked before “Change it”. Edit the request and send it. Files put back: 1. " + Said); Again("a fork");
            var open = CodeChangeDecisions.Listed(session).Where(c => !c.Restored && c.Decision == null).ToArray();
            check(open is [{ Path: "a.txt" } row] && Same(Raw(row.Before ?? "", row.BeforeBom), mine), $"{name}: the list has one open row, and it begins at the user's version: " + Rows(session) + " " + Line(open.LastOrDefault()?.Before ?? ""));
            Back("Undo all", CodeChangeDecisions.UndoAll(store, session, open), Said);
            check(!CodeChangeDecisions.Listed(session).Any(c => !c.Restored && c.Decision == null), $"{name}: and nothing is left to undo: " + Rows(session));
        }

        // What the user saves while a question is open is neither Mason's nor the command's.
        {
            var p = new Project(store, root, "command-card"); p.Session.CommitAfterRun = true; bool saved = false;
            p.Write("a.txt", "one\ntwo\n"); p.Write("b.txt", "bee\n"); p.Commit("start");
            await Do(p, "Change it", question => { if (question.Tool == "run_command" && !saved) { saved = true; File.WriteAllBytes(p.At("a.txt"), mine); } }, [See("a.txt"), Edit("a.txt", "one", "ONE"), Shell("echo more>> b.txt")]);
            check(saved && p.Run("show", "HEAD:a.txt") == "ONE\ntwo" && p.Run("show", "HEAD:b.txt") == "bee\nmore", "saved while a command waits for its answer: the commit after the run has Mason's version: " + Line(p.Run("show", "HEAD:a.txt")) + " · " + p.Committed?.Result);
            var went = Undo(p);
            check(Same(At(p.Root, "a.txt"), mine) && p.Read("b.txt") == "bee\n" && went is { Conflicts: ["a.txt"], Saved.Length: 0 } && p.Session.Detail.EndsWith("1 left as they are because they changed since: a.txt."),
                "and Undo takes back what the command did, and leaves and names yours: " + Files(p) + " · " + p.Session.Detail);
        }
        {
            var p = new Project(store, root, "edit-card", git: false); p.Session.Permission = CodePermission.ReviewEdits; int asked = 0;
            p.Write("a.txt", "one\ntwo\n");
            await new CodeEngine(store, new Script(See("a.txt"), Edit("a.txt", "one", "ONE"), See("a.txt"), Edit("a.txt", "two", "TWO"), See("a.txt"), Edit("a.txt", "two", "TWO")),
                (question, _) => { if (question.Tool == "edit_file" && ++asked == 2) File.WriteAllBytes(p.At("a.txt"), mine); return Task.FromResult(true); }, () => { }).Run(p.Session, "Change it", default);
            string left = Show(At(p.Root, "a.txt")); var went = Undo(p);
            check(asked == 3 && left.Contains("TWO") && left.Contains("mine") && Same(At(p.Root, "a.txt"), mine) && went.Saved is ["a.txt"], "saved while an edit waits for its answer: Undo goes back to that version: " + asked + " " + left + " · " + Files(p) + " · " + p.Session.Detail);
        }

        // Several files, one the user deleted and the run made again, and one nobody else touched.
        {
            var p = new Project(store, root, "several", git: false); string start = "one\ntwo\n", yours = "one\ntwo\nmine\n"; string[] names = ["a.txt", "b.txt", "c.txt", "d.txt", "gone.txt", "mason.txt"];
            foreach (var name in names) p.Write(name, start);
            CodeAction Append(string text) => Shell($"for %f in ({string.Join(" ", names)}) do @echo {text}>> %f");
            await Do(p, "Change them", Append("more"), () => { foreach (var name in names[..4]) p.Write(name, yours); File.Delete(p.At("gone.txt")); }, Append("and more"));
            var went = Undo(p);
            check(Files(p) == "a.txt one|two|mine|, b.txt one|two|mine|, c.txt one|two|mine|, d.txt one|two|mine|, mason.txt one|two|", "several files: each is as the user had it: " + Files(p));
            check(p.Session.Detail == "Undid “Change them”: 5 restored, 0 recreated, 1 removed. a.txt, b.txt, c.txt and 1 more went back to the versions you saved during the run.", "and they are named together: " + p.Session.Detail);
            check(SnapshotRestore.SavedIn(["a", "b"]) == "a and b went back to the versions you saved during the run." && SnapshotRestore.SavedIn(["a", "b", "c"]) == "a, b and c went back to the versions you saved during the run." && SnapshotRestore.SavedIn([]) == "", "the words for two, three and none");
        }

        // The last version the user saved counts, whatever the run did to the file before, and whatever kind of file it is.
        foreach (var git in new[] { false, true })
            foreach (var (name, path, last, steps) in new (string, string, byte[], Func<Project, object[]>)[]
            {
                ("saved twice", "a.txt", Raw("second\n"), p => [Shell("echo x>> a.txt"), () => p.Write("a.txt", "first\n"), Shell("echo y>> a.txt"), () => p.Write("a.txt", "second\n"), Shell("echo z>> a.txt")]),
                ("made again after a command deleted it", "a.txt", mine, p => [Shell("del a.txt"), () => File.WriteAllBytes(p.At("a.txt"), mine), Shell("echo more>> a.txt")]),
                ("made again after a patch deleted it", "a.txt", mine, p => [See("a.txt"), Patch("*** Delete File: a.txt"), () => File.WriteAllBytes(p.At("a.txt"), mine), Shell("echo more>> a.txt")]),
                ("a file that is no text", "a.bin", [0xff, 3], p => [Shell("copy /y one.bin a.bin"), () => File.WriteAllBytes(p.At("a.bin"), [0xff, 3]), Shell("copy /y two.bin a.bin")]),
                ("a file the run made", "new.txt", mine, p => [Make("new.txt", "new\n"), () => File.WriteAllBytes(p.At("new.txt"), mine), Shell("echo more>> new.txt")]),
                ("a new file of the user's", "yours.txt", mine, p => [See("a.txt"), () => File.WriteAllBytes(p.At("yours.txt"), mine), Shell("echo more>> yours.txt")]),
                ("put back by hand to the version before the run", "a.txt", Raw("one\ntwo\n"), p => [See("a.txt"), Edit("a.txt", "one", "ONE"), () => { Later(p.At("a.txt")); p.Write("a.txt", "one\ntwo\n"); }, See("a.txt"), Edit("a.txt", "two", "TWO")]),
                ("saved before a helper's first step", "a.txt", mine, p => [See("a.txt"), Edit("a.txt", "one", "ONE"), () => File.WriteAllBytes(p.At("a.txt"), mine), helper, See("a.txt"), Edit("a.txt", "two", "TWO"), Finish]),
                ("saved between two steps of a helper", "a.txt", mine, p => [helper, See("a.txt"), Edit("a.txt", "one", "ONE"), () => File.WriteAllBytes(p.At("a.txt"), mine), See("a.txt"), Edit("a.txt", "two", "TWO"), Finish]),
                ("saved before a helper's command", "a.txt", mine, p => [helper, See("a.txt"), Edit("a.txt", "one", "ONE"), () => File.WriteAllBytes(p.At("a.txt"), mine), Shell("echo more>> a.txt"), Finish, See("a.txt"), Edit("a.txt", "two", "TWO")])
            })
            {
                string at = name + (git ? ", with Git" : ", without Git");
                var p = new Project(store, root, "last-" + Guid.NewGuid().ToString("N")[..8], git); p.Write("a.txt", "one\ntwo\n"); File.WriteAllBytes(p.At("a.bin"), [0xff, 0]); File.WriteAllBytes(p.At("one.bin"), [0xff, 1, 1]); File.WriteAllBytes(p.At("two.bin"), [0xff, 2, 2, 2]);
                if (git) p.Commit("start");
                await Do(p, "Change it", steps(p));
                var left = At(p.Root, path); var went = Undo(p);
                check(Same(At(p.Root, path), last) && went.Saved.SequenceEqual([path]) && went.Conflicts.Length == 0, $"{at}: Undo goes back to the version the user saved last: {Show(At(p.Root, path))} · {p.Session.Detail}");
                went = CodeRewind.Redo(store, p.Session, p.Request.Id);
                check(Same(At(p.Root, path), left) && went.Conflicts.Length == 0, $"{at}: Redo brings what the run left: {Show(At(p.Root, path))}");
                if (path == "a.bin" || !p.Session.Changes.Any()) continue;
                string said = UndoAll(p);
                check(Same(At(p.Root, path), last) && said == path + Said["a.txt".Length..], $"{at}: so does Undo all: {Show(At(p.Root, path))} · {said}");
            }

        // The user deletes a file and the run makes it again: Undo takes that away, and there is no version of the user's to name.
        foreach (var way in new[] { "Undo run", "Undo all" })
        {
            var p = new Project(store, root, "deleted-" + way[5..], git: way == "Undo run"); p.Write("a.txt", "one\ntwo\n"); if (way == "Undo run") p.Commit("start");
            await Do(p, "Change it", See("a.txt"), Edit("a.txt", "one", "ONE"), () => File.Delete(p.At("a.txt")), Make("a.txt", "new\n"));
            string said = way == "Undo run" ? Undo(p) is { Restored: 0, Created: 0, Deleted: 1, Saved.Length: 0, Conflicts.Length: 0 } ? "" : p.Session.Detail : UndoAll(p);
            check(!File.Exists(p.At("a.txt")) && said == "", $"a file the user deleted meanwhile is gone again after {way}: {Files(p)} · {said}");
        }

        // Files only the user touched while the run worked are no part of it.
        foreach (var git in new[] { false, true })
        {
            var p = new Project(store, root, "only-yours" + (git ? "-git" : ""), git); foreach (var name in new[] { "a.txt", "b.txt", "c.txt", "e.txt" }) p.Write(name, name + "\n"); if (git) p.Commit("start");
            await Do(p, "Change it", See("a.txt"), Edit("a.txt", "a.txt", "by Mason"), () => { p.Write("c.txt", "mine\n"); p.Write("d.txt", "mine\n"); File.Delete(p.At("e.txt")); }, Shell("echo more>> b.txt"));
            string after = Files(p), listed = string.Join(", ", CodeTurnRewind.FilesOf(store, p.Session, p.Request).Order()), planned = string.Join(", ", CodeRewind.PreviewUndo(store, p.Session, p.Request).Select(c => c.Path).Order());
            check(listed == "a.txt, b.txt" && planned == listed, $"{(git ? "with" : "without")} Git: what only the user did is not listed as the run's: {listed} · {planned}");
            var went = Undo(p);
            check(Files(p) == "a.txt a.txt|, b.txt b.txt|, c.txt mine|, d.txt mine|" && went is { Restored: 2, Conflicts.Length: 0, Saved.Length: 0 }, $"{(git ? "with" : "without")} Git: Undo leaves the files only the user touched: {Files(p)} · {p.Session.Detail}");
            CodeRewind.Redo(store, p.Session, p.Request.Id);
            check(Files(p) == after, $"{(git ? "with" : "without")} Git: and Redo brings the rest back: {Files(p)}");
        }

        // What Mason does itself, whichever way, is never taken for the user's.
        foreach (var git in new[] { false, true })
        {
            var p = new Project(store, root, "own" + (git ? "-git" : ""), git); string text = string.Concat(Enumerable.Repeat("a long line of text\n", 130_000));
            p.Write("a.txt", "one\ntwo\n"); p.Write("long.txt", text); File.WriteAllBytes(p.At("a.bin"), [0xff, 0]); File.WriteAllBytes(p.At("one.bin"), [0xff, 1, 1]); if (git) p.Commit("start");
            var start = p.Files(); var twice = Shell("copy /y one.bin a.bin & echo more>> long.txt & echo more>> new.txt");
            await Do(p, "Change it", See("a.txt"), Edit("a.txt", "one", "ONE"), Shell("echo three>> a.txt"), See("a.txt"), Edit("a.txt", "two", "TWO"), Patch("*** Update File: a.txt", "@@", "-three", "+THREE"),
                helper, See("a.txt"), Edit("a.txt", "THREE", "3"), Finish, Shell("echo four>> a.txt"), Shell("del a.txt"), Make("a.txt", "again\n"), Shell("echo more>> a.txt"),
                twice, twice, Shell("del new.txt & echo new> new.txt"), Shell("move new.txt moved.txt"), Shell("echo more>> moved.txt"));
            check(p.Session.Changes.All(c => !c.FromSave) && Rows(p.Session) == "a.txt", $"{(git ? "with" : "without")} Git: nothing Mason did is taken for the user's: " + Rows(p.Session));
            var went = Undo(p);
            check(p.Files().SequenceEqual(start) && went is { Saved.Length: 0, Conflicts.Length: 0 }, $"{(git ? "with" : "without")} Git: and all of it goes back: {p.Session.Detail}");
        }

        // Going back several requests: the one before finds the user's version, so it leaves the file and names it.
        foreach (var way in new[] { "Rewind", "a fork" })
        {
            var p = new Project(store, root, "two-" + way.Replace(' ', '-'), git: way == "Rewind"); string yours = "ONE\nTWO\nmine\n"; p.Write("a.txt", "one\ntwo\n"); p.Write("b.txt", "bee\n"); if (way == "Rewind") p.Commit("start");
            await Do(p, "Request one", See("a.txt"), Edit("a.txt", "one", "ONE"), Shell("echo x>> b.txt")); var began = p.Request.Id;
            await Do(p, "Request two", See("a.txt"), Edit("a.txt", "two", "TWO"), () => p.Write("a.txt", yours), See("a.txt"), Edit("a.txt", "mine", "mine too"), Shell("echo y>> b.txt"));
            string after = Files(p); var plan = CodeTurnRewind.Plan(store, p.Session, began);
            check(plan.Files.SequenceEqual([new("a.txt", 1, 1, false), new("b.txt", 0, 2, false)]) && plan.BothDetail == "Undo 2 files and remove 2 replies", way + " over two requests: the question counts the lines that go back: " + string.Join(", ", plan.Files.Select(f => f.ToString())));
            string said; string[] conflicts;
            if (way == "Rewind") { var done = CodeTurnRewind.Apply(store, p.Session, began, RewindScope.Files); (said, conflicts) = (done.Summary, done.Files!.Conflicts); }
            else { var (made, files) = CodeSessionTransfer.Fork(store, p.Session, began, restoreFiles: true); (said, conflicts) = (made.Detail, files!.Conflicts); }
            check(Files(p) == "a.txt " + Line(yours) + ", b.txt bee|" && conflicts is ["a.txt"] && said.EndsWith(way == "Rewind" ? " · 2 files put back. " + Said[..^1] + ". Left as they are because they changed since: a.txt."
                : " Files put back: 2; changed since and left alone: a.txt. " + Said), way + " over two requests keeps the user's version and says both: " + Files(p) + " · " + said);
            if (way == "Rewind") check(p.Session.Messages[^1].Content.Contains("Left as they are because they changed since: a.txt") && p.Session.Messages[^1].Content.EndsWith("Back at the version the user saved while you worked: a.txt"), "and the model is told: " + p.Session.Messages[^1].Content);
            foreach (var _ in new[] { 1, 2 }) CodeRewind.Redo(store, p.Session, CodeRewind.LatestRedoable(p.Session)!.Id);
            check(Files(p) == after, way + " over two requests: Redo ends where the second one did: " + Files(p));
        }
        {
            // The user brings back what the request before had left. That one can go back too then, and no version of the user's is left.
            var p = new Project(store, root, "left-by-one", git: false); p.Write("a.txt", "one\ntwo\n");
            await Do(p, "Request one", See("a.txt"), Edit("a.txt", "one", "ONE")); var began = p.Request.Id;
            await Do(p, "Request two", See("a.txt"), Edit("a.txt", "two", "TWO"), () => p.Write("a.txt", "ONE\ntwo\n"), See("a.txt"), Edit("a.txt", "two", "2"));
            string said = CodeTurnRewind.Apply(store, p.Session, began, RewindScope.Files).Summary;
            check(p.Read("a.txt") == "one\ntwo\n" && said == "Rewound to before “Request one” · 1 file put back.", "the user's version is what the request before had left: all the way back: " + Files(p) + " · " + said);
        }
        {
            // Mason was closed in the middle of the second request, so only its own notes say what it did.
            var p = new Project(store, root, "closed", git: false); p.Write("a.txt", "one\ntwo\n"); p.Write("b.txt", "bee\n");
            await Do(p, "Request one", See("b.txt"), Edit("b.txt", "bee", "BEE")); var began = p.Request.Id;
            await Do(p, "Request two", See("a.txt"), Edit("a.txt", "one", "ONE"), () => File.WriteAllBytes(p.At("a.txt"), mine), See("a.txt"), Edit("a.txt", "two", "TWO"));
            p.Request.SnapshotBefore = p.Request.SnapshotAfter = null;
            string said = CodeTurnRewind.Apply(store, p.Session, began, RewindScope.Files).Summary;
            check(Same(At(p.Root, "a.txt"), mine) && p.Read("b.txt") == "bee\n" && said == "Rewound to before “Request one” · 2 files put back. " + Said, "a request Mason was closed in: Rewind goes back to the user's version: " + Files(p) + " · " + said);
        }
        {
            // The user stops the run after its last edit.
            var p = new Project(store, root, "stopped"); p.Write("a.txt", "one\ntwo\n"); p.Commit("start"); using var stop = new CancellationTokenSource();
            try { await new CodeEngine(store, new Script(See("a.txt"), Edit("a.txt", "one", "ONE"), () => File.WriteAllBytes(p.At("a.txt"), mine), See("a.txt"), Edit("a.txt", "two", "TWO"), () => stop.Cancel()), (_, _) => Task.FromResult(true), () => { }).Run(p.Session, "Change it", stop.Token); }
            catch (OperationCanceledException) { }
            string left = Files(p); Undo(p);
            check(left.Contains("TWO") && Same(At(p.Root, "a.txt"), mine) && p.Session.Detail.EndsWith(Said), "a run the user stopped: " + left + " · " + Files(p) + " · " + p.Session.Detail);
        }
        {
            // The run puts the commit's version over the user's, and commits.
            var p = new Project(store, root, "over-it"); p.Write("a.txt", "one\ntwo\n"); p.Write("b.txt", "bee\n"); p.Commit("start");
            await Do(p, "Change it", See("a.txt"), Edit("a.txt", "one", "ONE"), () => File.WriteAllBytes(p.At("a.txt"), mine), Git("checkout", "--", "a.txt"), Shell("echo more>> b.txt"), Git("commit", "-qam", "by the model"));
            string left = Files(p); Undo(p);
            check(left.StartsWith("a.txt one|two|,") && Same(At(p.Root, "a.txt"), mine) && p.Read("b.txt") == "bee\n" && p.Session.Detail.EndsWith(Said), "the run's own git checkout went over the user's version: Undo brings it back: " + left + " · " + Files(p) + " · " + p.Session.Detail);
            CodeRewind.Redo(store, p.Session, p.Request.Id);
            check(Files(p) == left, "and Redo the commit's: " + Files(p));
        }
        {
            // A program Mason started writes on its own between two steps. That can be the user's work as well, so it stays and is named.
            var p = new Project(store, root, "job", git: false); p.Session.Permission = CodePermission.Auto; p.Write("a.txt", "one\ntwo\n"); p.Write("b.txt", "bee\n");
            void Wait() { for (int i = 0; i < 100 && !p.Read("a.txt").Contains("job"); i++) Thread.Sleep(100); }
            string Job() => System.Text.Json.JsonDocument.Parse(p.Session.Activities.Last(a => a.Tool == "start_job").Result).RootElement.GetProperty("id").GetString()!;
            await Do(p, "Change it", See("a.txt"), Edit("a.txt", "one", "ONE"), ScriptedRun.Tool("enable_tools", new { group = "jobs" }), ScriptedRun.Tool("start_job", new { executable = Path.Combine(Environment.SystemDirectory, "cmd.exe"), arguments = new[] { "/d", "/c", "ping -n 3 127.0.0.1 >nul & echo job>> a.txt" }, directory = "." }),
                (Action)Wait, Shell("echo more>> b.txt"), () => ScriptedRun.Tool("poll_job", new { id = Job(), wait_ms = 3000 }));
            string left = p.Read("a.txt"); var went = Undo(p);
            check(left.Contains("job") && p.Read("a.txt") == left && p.Read("b.txt") == "bee\n" && went is { Conflicts: ["a.txt"], Saved.Length: 0 }, "what a job wrote between two steps stays and is named: " + Files(p) + " · " + p.Session.Detail);
        }
        {
            // Right at the end: the user saves while the last snapshot is taken, once before it reads the file and once after.
            var p = new Project(store, root, "at-the-end", git: false); string[] names = ["before.txt", "after.txt", "other.txt"]; foreach (var name in names) p.Write(name, "start\n");
            string settings = store.SettingsRoot; WorkspaceSnapshot first = null!; var (saves, _) = CodeUserSaves.Start(settings, p.Root, () => (first = CodeSnapshots.Capture(settings, p.Root)).Id);
            await saves.Enter(); foreach (var name in names) p.Write(name, "by Mason\n"); await saves.Leave(); saves.Last();
            p.Write("before.txt", "my own\n"); var last = CodeSnapshots.Capture(settings, p.Root); p.Write("after.txt", "my own, too\n");
            CodeSnapshots.Finish(settings, p.Root, first.Id, last, saves);
            var went = CodeSnapshots.Restore(settings, p.Root, last.Id, first.Id);
            check(Files(p) == "after.txt my own, too|, before.txt my own|, other.txt start|" && went.Conflicts.Order().SequenceEqual(["after.txt", "before.txt"]) && went.Restored == 1, "saved while the last snapshot is taken: neither is lost: " + Files(p) + " · " + string.Join(", ", went.Conflicts));
        }
        foreach (var git in new[] { true, false })
        {
            // Whose work a file holds: what the user saved and a later step of the run changed.
            var p = new Project(store, root, "under" + (git ? "-git" : ""), git); string[] names = ["edited.txt", "command.txt", "later.txt", "touched.txt", "same.txt", "deleted.txt", "masons.txt"]; foreach (var name in names) p.Write(name, "start\n"); if (git) p.Commit("start");
            var (saves, _) = CodeUserSaves.Start(store.SettingsRoot, p.Root, () => CodeSnapshots.Capture(store.SettingsRoot, p.Root).Id);
            async Task Step(Action work) { await saves.Enter(); work(); await saves.Leave(); }
            async Task ByTool(string path, string text) { using var writing = await saves.Write(); writing.Found(path); p.Write(path, text); writing.Wrote(path, CodeProtocol.Hash(Raw(text))); }
            await ByTool("masons.txt", "by Mason\n");
            foreach (var name in new[] { "edited.txt", "command.txt", "touched.txt" }) p.Write(name, "mine\n");
            // An editor writes a file again although nothing changed in it.
            p.Write("same.txt", "start\n"); File.Delete(p.At("deleted.txt")); p.Write("new.txt", "mine\n");
            await ByTool("edited.txt", "mine, by Mason\n"); await ByTool("same.txt", "by Mason\n"); await ByTool("new.txt", "mine, by Mason\n");
            await Step(() => { p.Write("command.txt", "mine, by Mason\n"); p.Write("touched.txt", "mine\n"); p.Write("deleted.txt", "by Mason\n"); p.Write("masons.txt", "again\n"); });
            await ByTool("later.txt", "by Mason\n"); p.Write("later.txt", "by Mason, mine\n");
            check(string.Join(", ", saves.Under().Order()) == "command.txt, deleted.txt, edited.txt, new.txt", $"{(git ? "with" : "without")} Git: the files that hold the user's work under Mason's: " + string.Join(", ", saves.Under().Order()));
        }
    }
}

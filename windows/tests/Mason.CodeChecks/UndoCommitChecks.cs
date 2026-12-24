using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mason;
using Mason.Code;

/// <summary>docs/design/review-fixes.md §2 and §3 on Windows: Undo, Redo and Rewind around ignored files, commits the run made,
/// other commits and branches, and "Also commit after each run". Every run goes through the real engine with real Git.</summary>
static class UndoCommitChecks
{
    static CodeAction Tool(string name, object args) => new("", name, JsonSerializer.SerializeToElement(args));
    static CodeAction Git(params string[] args) => Tool("run_command", new { executable = "git", arguments = args, directory = "." });
    static CodeAction Shell(string line) => Tool("run_command", new { executable = Path.Combine(Environment.SystemDirectory, "cmd.exe"), arguments = new[] { "/d", "/c", line }, directory = "." });

    sealed class Script(CodeAction[] steps, Action? last) : ICodeModel
    {
        int step;
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct)
        {
            if (step < steps.Length) return Task.FromResult(steps[step++]);
            last?.Invoke();
            return Task.FromResult(new CodeAction("The files are ready now.", null, default));
        }
    }

    /// <summary>A project in a fresh folder, with its session and what the checks need to look at it.</summary>
    internal sealed class Project
    {
        public readonly string Root; public readonly CodeStore Store; public readonly CodeSession Session;
        public Project(CodeStore store, string area, string name, bool git = true)
        {
            Root = Directory.CreateDirectory(Path.Combine(area, name)).FullName; Store = store;
            Session = store.New(Root); Session.Permission = CodePermission.WorkspaceEdits; Session.Mode = "build";
            if (!git) return;
            Run("init", "-q", "-b", "main"); Settings();
        }
        public void Settings()
        {
            Run("config", "user.name", "Check"); Run("config", "user.email", "check@localhost");
            Run("config", "commit.gpgsign", "false"); Run("config", "core.autocrlf", "false");
        }
        public string Run(params string[] args)
        {
            var start = new ProcessStartInfo("git") { WorkingDirectory = Root, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, CreateNoWindow = true };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!; process.StandardInput.Close(); var errors = process.StandardError.ReadToEndAsync(); var output = process.StandardOutput.ReadToEnd(); process.WaitForExit();
            if (process.ExitCode != 0) throw new Exception("git " + string.Join(" ", args) + ": " + errors.Result);
            return output.ReplaceLineEndings("\n").TrimEnd('\n');
        }
        public string At(string path) => Path.Combine(Root, path.Replace('/', Path.DirectorySeparatorChar));
        public void Write(string path, string text) { Directory.CreateDirectory(Path.GetDirectoryName(At(path))!); File.WriteAllText(At(path), text); }
        public string Read(string path) => File.Exists(At(path)) ? File.ReadAllText(At(path)) : "<none>";
        public void Commit(string message) { Run("add", "-A"); Run("commit", "-q", "-m", message); }
        public string Head => Run("rev-parse", "HEAD");
        /// <summary>Every file outside .git, with what is in it.</summary>
        public SortedDictionary<string, string> Files()
        {
            var all = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var path in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
            {
                var name = Path.GetRelativePath(Root, path).Replace('\\', '/');
                if (!name.StartsWith(".git/", StringComparison.Ordinal)) all[name] = Encoding.UTF8.GetString(File.ReadAllBytes(path));
            }
            return all;
        }
        /// <summary>One request through the engine: these steps, then an answer. <paramref name="last"/> runs just before the answer.</summary>
        public async Task Do(string request, Action? last, params CodeAction[] steps)
        {
            int first = Session.Activities.Count;
            await new CodeEngine(Store, new Script(steps, last), (_, _) => Task.FromResult(true), () => { }).Run(Session, request, default);
            var bad = Session.Activities.Skip(first).FirstOrDefault(a => a.State != "Completed" || a.ExitCode is > 0);
            if (Session.State != "Completed" || bad != null) throw new Exception("The scripted run did not go as written: " + Session.State + " · " + Session.Detail + " · " + bad?.Tool + " " + bad?.Arguments + " " + bad?.Result);
        }
        public CodeTurn Request => Session.Turns.Last(t => t.Role == "user");
        public string Commits => Run("log", "--format=%s");
        public CodeActivity? Committed => Session.Activities.LastOrDefault(a => a.Tool == "commit_run");
    }

    static string Differences(SortedDictionary<string, string> wanted, SortedDictionary<string, string> found) =>
        string.Join(", ", wanted.Keys.Union(found.Keys).Order(StringComparer.Ordinal).Where(k => wanted.GetValueOrDefault(k) != found.GetValueOrDefault(k))
            .Select(k => k + (found.ContainsKey(k) ? wanted.ContainsKey(k) ? " has other content" : " is there" : " is gone")));

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "undo-commits-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "sessions"), Path.Combine(root, "profile"));

        // Undo, Redo and Rewind around one run: the files go back, come again and go back; the commits stay as they are.
        async Task Round(string name, Project project, string[] changed, params CodeAction[] steps)
        {
            var before = project.Files();
            await project.Do("Do the work: " + name, null, steps);
            var after = project.Files(); var log = project.Run("log", "--all", "--format=%H"); var id = project.Request.Id;
            var listed = CodeTurnRewind.FilesOf(project.Store, project.Session, project.Request).Order(StringComparer.Ordinal).ToArray();
            // The card's count: outside Git only the edit tools' files are counted, as before.
            int counted = project.Session.Ending?.Kept ?? -1;
            check(listed.SequenceEqual(changed.Order(StringComparer.Ordinal)) && (counted == changed.Length || name == "a repository made by the run"),
                name + ": the run's files are listed: " + string.Join(", ", listed) + " · " + counted);
            var plan = CodeRewind.PreviewUndo(project.Store, project.Session, project.Request);
            check(plan.All(c => !c.Conflict) && plan.Length == changed.Length, name + ": nothing is taken for the user's own change: " + string.Join(", ", plan.Select(c => c.Path + (c.Conflict ? " !" : ""))));
            var undone = CodeRewind.Undo(project.Store, project.Session, id);
            check(Differences(before, project.Files()) == "", name + ": Undo puts the files back as they were: " + Differences(before, project.Files()) + " · " + undone);
            var redone = CodeRewind.Redo(project.Store, project.Session, id);
            check(Differences(after, project.Files()) == "", name + ": Redo brings the run's files again: " + Differences(after, project.Files()) + " · " + redone);
            CodeTurnRewind.Apply(project.Store, project.Session, id, RewindScope.Files);
            check(Differences(before, project.Files()) == "", name + ": Rewind puts the files back: " + Differences(before, project.Files()));
            check(project.Run("log", "--all", "--format=%H") == log, name + ": the commits themselves stay");
        }

        // §2: what the ignore rules hid before the run is never deleted, however short the list is afterwards.
        Project Hidden(string name)
        {
            var p = new Project(store, root, name);
            p.Write("app.cs", "one\n"); p.Commit("first");
            p.Write(".gitignore", "local.db\nuploads/\n*.log\n"); p.Write("app.cs", "two\n"); p.Commit("second");
            p.Write("local.db", "my data"); p.Write("uploads/photo.jpg", "a photo"); p.Write("uploads/deep/other.jpg", "another"); p.Write("notes.log", "a log");
            return p;
        }
        var older = Hidden("older-commit");
        await Round("an older commit with a shorter ignore list", older, [".gitignore", "app.cs"], Git("checkout", "-q", "HEAD~1"));
        var rewritten = Hidden("ignore-rewritten");
        await Round("a rewritten .gitignore", rewritten, [".gitignore"], Tool("read_file", new { path = ".gitignore" }), Tool("edit_file", new { path = ".gitignore", old_text = "local.db\nuploads/\n", new_text = "" }));
        var hiding = new Project(store, root, "ignore-longer");
        hiding.Write("app.cs", "one\n"); hiding.Commit("first"); hiding.Write("local.db", "my data"); hiding.Write("out/a.txt", "a");
        await Round("a longer ignore list", hiding, [".gitignore"], Tool("write_file", new { path = ".gitignore", content = "local.db\nout/\n" }));
        check(hiding.Read("local.db") == "my data" && hiding.Read("out/a.txt") == "a", "a file the run only hid is neither deleted nor listed");

        // The same without Git, where the snapshot walks the folder.
        var plain = new Project(store, root, "no-git", git: false);
        plain.Write("app.cs", "one\n"); plain.Write(".gitignore", "local.db\nuploads/\n"); plain.Write("local.db", "my data"); plain.Write("uploads/photo.jpg", "a photo");
        var plainBefore = plain.Files();
        await plain.Do("Shorten the ignore list", null, Tool("write_file", new { path = "new.txt", content = "new\n" }), Shell("echo #> .gitignore"));
        var plainAfter = plain.Files();
        check(CodeTurnRewind.FilesOf(store, plain.Session, plain.Request).Order(StringComparer.Ordinal).SequenceEqual([".gitignore", "new.txt"]), "without Git, a file the rules hid before the run is not listed as made by it");
        CodeRewind.Undo(store, plain.Session, plain.Request.Id);
        check(Differences(plainBefore, plain.Files()) == "", "without Git, Undo leaves what the ignore rules hid alone: " + Differences(plainBefore, plain.Files()));
        CodeRewind.Redo(store, plain.Session, plain.Request.Id);
        check(Differences(plainAfter, plain.Files()) == "", "without Git, Redo brings the run's files again: " + Differences(plainAfter, plain.Files()));

        // Redo goes back the way Undo came: what was undone last comes first. Requests on one file show it, one of them changing nothing.
        var several = new Project(store, root, "several-requests", git: false); several.Write("a.txt", "0");
        CodeAction[] Write(string text) => [Tool("read_file", new { path = "a.txt" }), Tool("write_file", new { path = "a.txt", content = text })];
        string Go(bool undo, int times) => string.Join(" | ", Enumerable.Range(0, times).Select(_ =>
        {
            if ((undo ? CodeRewind.LatestUndoable(several.Session) : CodeRewind.LatestRedoable(several.Session)) is not { } turn) return "nothing";
            var moved = undo ? CodeRewind.Undo(store, several.Session, turn.Id) : CodeRewind.Redo(store, several.Session, turn.Id);
            return several.Read("a.txt") + (moved.Conflicts.Length > 0 ? " (left alone)" : "");
        }));
        await several.Do("Write 1", null, Write("1")); var firstRequest = several.Request.Id;
        await several.Do("Write 2", null, Write("1 2")); await several.Do("Say hello", null); await several.Do("Write 3", null, Write("1 2 3"));
        const string back = "1 2 | 1 2 | 1 | 0 | nothing", forward = "1 | 1 2 | 1 2 | 1 2 3 | nothing";
        string went = Go(true, 5), came = Go(false, 5);
        check(went == back && came == forward, "several requests on one file go back and come again in turn: " + went + " · " + came);
        Go(true, 4); foreach (var turn in several.Session.Turns) turn.UndoNumber = null;
        came = Go(false, 5); check(came == forward, "so they do in a session that an older version undid: " + came);
        CodeTurnRewind.Apply(store, several.Session, firstRequest, RewindScope.Files);
        went = several.Read("a.txt"); came = Go(false, 5); check(went == "0" && came == forward, "and after a rewind of the files: " + went + " · " + came);
        Go(true, 1); CodeTurnRewind.Apply(store, several.Session, firstRequest, RewindScope.Files);
        came = Go(false, 5); check(came == forward, "one that was undone before the rewind comes last: " + came);
        Go(true, 1); await several.Do("Write 4", null, Write("1 2 4"));
        went = Go(true, 1); came = Go(false, 2); check(went == "1 2" && came == "1 2 4 | 1 2 4 (left alone)", "a request made after an undo comes back before the one undone earlier: " + went + " · " + came);
        Go(true, 2); var saved = JsonNode.Parse(File.ReadAllText(Path.Combine(store.Root, "code-sessions", several.Session.Id.ToString("N") + ".json")))!["Turns"]!.AsArray().Select(t => (int?)t!["UndoNumber"]).ToArray();
        check(saved.SequenceEqual(several.Session.Turns.Select(t => t.UndoNumber)) && saved.Count(n => n != null) == 2, "the order is saved with the session: " + string.Join(", ", saved.Select(n => n?.ToString() ?? "-")));

        // A file over the size limit is noted too: shrinking it is not a new file.
        var large = new Project(store, root, "over-the-limit", git: false);
        large.Write("a.txt", "a\n"); using (var big = File.Create(large.At("video.bin"))) big.SetLength(CodeSnapshots.MaxFileBytes + 1);
        await large.Do("Shrink it", null, Shell("echo small> video.bin"));
        CodeRewind.Undo(store, large.Session, large.Request.Id);
        check(File.Exists(large.At("video.bin")), "Undo does not delete a file that was too large to keep before the run");

        // What a run hides was known before it, so a file it also deletes or changes there comes back too.
        foreach (var where in new[] { "no Git", "not in Git", "in Git", "in Git, and the run commits" })
        {
            var p = new Project(store, root, "hidden-" + where.Replace(",", "").Replace(' ', '-').ToLowerInvariant(), git: where != "no Git");
            p.Write("app.cs", "one\n"); if (where == "not in Git") p.Commit("first");
            p.Write("dist/gone.js", "mine"); p.Write("dist/deep/changed.js", "mine"); p.Write("dist/same.js", "mine"); if (where.StartsWith("in Git")) p.Commit("first");
            var p1 = p.Files();
            await p.Do("Leave the output out of Git", null, [Tool("write_file", new { path = ".gitignore", content = "dist/\n" }), Shell("del dist\\gone.js & echo other> dist\\deep\\changed.js"),
                .. where.EndsWith("commits") ? new[] { Git("add", "-A"), Git("commit", "-q", "-m", "by the run") } : []]);
            var p2 = p.Files();
            check(CodeTurnRewind.FilesOf(store, p.Session, p.Request).Order(StringComparer.Ordinal).SequenceEqual([".gitignore", "dist/deep/changed.js", "dist/gone.js"]),
                "a folder the run hides, " + where + ": what it deleted and changed there is listed: " + string.Join(", ", CodeTurnRewind.FilesOf(store, p.Session, p.Request)));
            var undone = CodeRewind.Undo(store, p.Session, p.Request.Id);
            check(Differences(p1, p.Files()) == "" && undone.Conflicts.Length + undone.NotPutBack.Length == 0, "a folder the run hides, " + where + ": Undo puts all of it back: " + Differences(p1, p.Files()));
            CodeRewind.Redo(store, p.Session, p.Request.Id);
            check(Differences(p2, p.Files()) == "", "a folder the run hides, " + where + ": Redo brings the run's files again: " + Differences(p2, p.Files()));
            // Two runs back, where neither end of the later one saw the folder.
            await p.Do("Go on", null, Tool("write_file", new { path = "b.txt", content = "b\n" }));
            var rewound = CodeTurnRewind.Apply(store, p.Session, p.Session.Turns.First(t => t.Role == "user").Id, RewindScope.Files);
            check(p.Read("dist/gone.js") == "mine" && (p.Read("dist/deep/changed.js") == "mine" || rewound.Files!.Conflicts.SequenceEqual(["dist/deep/changed.js"])),
                "a folder the run hides, " + where + ": Rewind over two runs puts a file back or names it: " + Differences(p1, p.Files()) + " · " + string.Join(", ", rewound.Files!.Conflicts));
        }
        // What can't be read any more can't be put back safely, so it is named.
        var grown = new Project(store, root, "grown-too-large", git: false);
        grown.Write("a.txt", "a\n"); grown.Write("log.txt", "short\n");
        using (var log = File.Create(Path.Combine(root, "large.log"))) log.SetLength(CodeSnapshots.MaxFileBytes + 1);
        await grown.Do("Fill the log", null, Shell("copy /y ..\\large.log log.txt"), Tool("write_file", new { path = "b.txt", content = "b\n" }));
        var left = CodeRewind.Undo(store, grown.Session, grown.Request.Id);
        check(left.Conflicts.SequenceEqual(["log.txt"]) && grown.Read("b.txt") == "<none>", "a file that grew past the limit during the run is left as it is and named: " + left);

        // §3: commits the run makes itself.
        Project Tracked(string name)
        {
            var p = new Project(store, root, name);
            p.Write("a.txt", "one\n"); p.Write("b.txt", "bee\n"); p.Write("gone.txt", "to delete\n"); p.Commit("start");
            return p;
        }
        await Round("a commit", Tracked("commit"), ["a.txt", "gone.txt", "new/n.txt"],
            Tool("read_file", new { path = "a.txt" }), Tool("edit_file", new { path = "a.txt", old_text = "one", new_text = "two" }), Tool("write_file", new { path = "new/n.txt", content = "new\n" }),
            Shell("del gone.txt"), Git("add", "-A"), Git("commit", "-q", "-m", "by the model"));
        var began = Tracked("with-own-edits");
        began.Write("b.txt", "my own edit\n"); began.Write("mine.txt", "not added yet\n");
        await Round("a commit that takes the user's open edits along", began, ["a.txt"], Shell("echo two> a.txt"), Git("add", "-A"), Git("commit", "-q", "-m", "everything"));
        await Round("two commits", Tracked("two-commits"), ["a.txt", "b.txt"],
            Shell("echo two> a.txt"), Git("commit", "-q", "-a", "-m", "a"), Shell("echo boo> b.txt"), Git("commit", "-q", "-a", "-m", "b"));
        await Round("git commit --amend", Tracked("amend"), ["a.txt"], Shell("echo two> a.txt"), Git("commit", "-q", "-a", "--amend", "-m", "start again"));
        var reset = Tracked("reset");
        reset.Write("a.txt", "two\n"); reset.Write("more.txt", "more\n"); reset.Commit("second"); reset.Write("b.txt", "an open edit\n");
        await Round("git reset --hard", reset, ["a.txt", "b.txt", "more.txt"], Git("reset", "-q", "--hard", "HEAD~1"));
        var stash = Tracked("stash");
        stash.Write("a.txt", "an open edit\n"); stash.Write("untracked.txt", "new\n");
        await Round("git stash", stash, ["a.txt", "untracked.txt"], Git("stash", "-q", "-u"));
        var branch = Tracked("branch");
        branch.Run("switch", "-q", "-c", "other"); branch.Write("a.txt", "other\n"); branch.Write("only/there.txt", "there\n"); File.Delete(branch.At("gone.txt")); branch.Commit("other"); branch.Run("switch", "-q", "main");
        await Round("another branch", branch, ["a.txt", "gone.txt", "only/there.txt"], Git("switch", "-q", "other"));
        check(branch.Run("branch", "--show-current") == "other", "another branch: Undo does not switch back");
        await Round("a rename", Tracked("rename"), ["a.txt", "moved/a.txt"], Shell("mkdir moved"), Git("mv", "a.txt", "moved/a.txt"), Git("commit", "-q", "-m", "moved"));
        var first = new Project(store, root, "first-commit");
        first.Write("a.txt", "one\n");
        await Round("a first commit", first, ["b.txt"], Tool("write_file", new { path = "b.txt", content = "bee\n" }), Git("add", "-A"), Git("commit", "-q", "-m", "first"));
        var made = new Project(store, root, "made-a-repository", git: false);
        made.Write("a.txt", "one\n"); made.Write("sub/b.txt", "bee\n");
        await Round("a repository made by the run", made, ["a.txt"], Shell("echo two> a.txt"), Git("init", "-q"), Git("add", "-A"), Git("-c", "user.name=Check", "-c", "user.email=check@localhost", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "first"));
        var names = new Project(store, root, "names");
        string[] odd = ["with space.txt", "it's 'quoted'.txt", "ünïcødé ✓.txt", "名前/ファイル.txt", "a,b;c=d.txt", "[x]{y}$z%.txt"];
        foreach (var name in odd) names.Write(name, "one\n");
        names.Commit("names");
        await Round("names with spaces, quotes and other alphabets", names, odd, [.. odd.SelectMany(n => new[] { Tool("read_file", new { path = n }), Tool("write_file", new { path = n, content = "two\n" }) }), Git("add", "-A"), Git("commit", "-q", "-m", "names again")]);
        var endings = new Project(store, root, "line-endings");
        endings.Run("config", "core.autocrlf", "true"); endings.Write("a.txt", "one\r\ntwo\r\n"); endings.Write("lf.txt", "one\ntwo\n"); endings.Commit("start");
        await Round("line endings Git converts", endings, ["a.txt", "lf.txt"], Shell("(echo three)> a.txt"), Tool("read_file", new { path = "lf.txt" }), Tool("write_file", new { path = "lf.txt", content = "three\n" }), Git("commit", "-q", "-a", "-m", "changed"));

        // Files the user changed after the run stay theirs, across the run's commit.
        var later = Tracked("changed-since");
        await later.Do("Change and commit", null, Shell("echo two> a.txt& echo boo> b.txt"), Git("commit", "-q", "-a", "-m", "by the model"));
        later.Write("a.txt", "my later edit\n");
        var kept = CodeRewind.Undo(store, later.Session, later.Request.Id);
        check(kept.Conflicts.SequenceEqual(["a.txt"]) && later.Read("a.txt") == "my later edit\n" && later.Read("b.txt") == "bee\n", "Undo past a commit leaves a file changed since alone and names it: " + string.Join(", ", kept.Conflicts));
        later.Write("b.txt", "mine now\n");
        var again = CodeRewind.Redo(store, later.Session, later.Request.Id);
        check(again.Conflicts.Order().SequenceEqual(["a.txt", "b.txt"]) && later.Read("a.txt") == "my later edit\n" && later.Read("b.txt") == "mine now\n", "Redo past a commit never writes over the user's own edit: " + string.Join(", ", again.Conflicts));

        await CommitAfterRun(store, root, check);
        await Older(store, root, check);
    }

    /// <summary>"Also commit after each run" builds on the commit that is current and holds what is left.</summary>
    static async Task CommitAfterRun(CodeStore store, string root, Action<bool, string> check)
    {
        Project On(string name)
        {
            var p = new Project(store, root, name); p.Session.CommitAfterRun = true;
            p.Write("a.txt", "one\n"); p.Write("b.txt", "bee\n"); p.Commit("start");
            return p;
        }
        var all = On("commit-nothing-left");
        await all.Do("Change a and commit it", null, Shell("echo two> a.txt"), Git("commit", "-q", "-a", "-m", "by the model"));
        check(all.Commits == "by the model\nstart" && all.Run("show", "HEAD:a.txt") == "two" && all.Run("status", "--porcelain") == "" && all.Committed == null,
            "changes the model committed are not committed again, and nothing is said: " + all.Commits.ReplaceLineEndings(" | ") + " · " + all.Committed?.Result);
        var edited = On("commit-edit-tool");
        await edited.Do("Edit a and commit it", null, Tool("read_file", new { path = "a.txt" }), Tool("edit_file", new { path = "a.txt", old_text = "one", new_text = "two" }), Git("commit", "-q", "-a", "-m", "by the model"));
        check(edited.Commits == "by the model\nstart" && edited.Committed == null, "the same for a file an edit tool changed: " + edited.Commits.ReplaceLineEndings(" | ") + " · " + edited.Committed?.Result);
        var part = On("commit-the-rest");
        await part.Do("Change both, commit one", () => part.Write("mine.txt", "mine\n"), Shell("echo two> a.txt"), Git("commit", "-q", "-a", "-m", "by the model"), Tool("read_file", new { path = "b.txt" }),
            Tool("edit_file", new { path = "b.txt", old_text = "bee", new_text = "boo" }), Shell("echo made> made.txt"));
        check(part.Commits == "The files are ready now\nby the model\nstart" && part.Run("show", "--name-only", "--format=", "HEAD") == "b.txt\nmade.txt" && part.Run("status", "--porcelain") == "?? mine.txt" &&
            part.Committed?.Result == "Committed 2 files.", "what the model left is committed on top of its commit, without the user's file: " + part.Commits.ReplaceLineEndings(" | ") + " · " + part.Committed?.Result);
        check(part.Run("log", "-1", "--format=%b").Trim() == "Changed by Mason:\n- b.txt\n- made.txt", "the message names the files that are in the commit");
        var user = On("commit-user-edit");
        await user.Do("Change a and commit it", () => user.Write("a.txt", "my own edit\n"), Shell("echo two> a.txt"), Git("commit", "-q", "-a", "-m", "by the model"));
        check(user.Commits == "by the model\nstart" && user.Run("show", "HEAD:a.txt") == "two" && user.Read("a.txt") == "my own edit\n", "an edit the user makes meanwhile to a file the model committed stays out: " + user.Commits.ReplaceLineEndings(" | "));
        var other = On("commit-other-branch");
        other.Run("branch", "other");
        await other.Do("Make a file on the other branch", null, Shell("echo made> made.txt"), Git("switch", "-q", "other"));
        check(other.Run("branch", "--show-current") == "other" && other.Commits == "The files are ready now\nstart" && other.Run("log", "--format=%s", "main") == "start", "the commit goes to the branch that is current when the run ends");
        var none = new Project(store, root, "commit-first"); none.Session.CommitAfterRun = true;
        none.Write("mine.txt", "mine\n");
        await none.Do("Make a file", null, Tool("write_file", new { path = "a b ü.txt", content = "one\n" }));
        check(none.Commits == "The files are ready now" && none.Run("ls-tree", "-r", "-z", "--name-only", "HEAD") == "a b ü.txt\0" && none.Committed?.Result == "Committed 1 file.", "the first commit of a new repository holds only the run's file: " + none.Committed?.Result);
        var ignored = On("commit-ignored");
        ignored.Write(".gitignore", "secret.txt\n"); ignored.Commit("ignore");
        await ignored.Do("Write an ignored file", null, Tool("write_file", new { path = "secret.txt", content = "one\n" }));
        check(ignored.Commits == "ignore\nstart" && ignored.Committed == null, "a file Git ignores needs no commit and gives no error: " + ignored.Committed?.Result);
        var merging = On("commit-mid-merge");
        merging.Run("switch", "-q", "-c", "other"); merging.Write("other.txt", "other\n"); merging.Commit("other"); merging.Run("switch", "-q", "main"); merging.Write("c.txt", "sea\n"); merging.Commit("main");
        await merging.Do("Start a merge", null, Git("merge", "-q", "--no-commit", "other"), Shell("echo made> made.txt"));
        check(merging.Commits == "main\nstart" && merging.Committed?.Result == "Not committed: a merge or rebase is not finished yet." && File.Exists(Path.Combine(merging.Root, ".git", "MERGE_HEAD")), "a merge in progress is not concluded behind the user's back: " + merging.Committed?.Result);
    }

    /// <summary>Snapshots an earlier version took, lists that were cut off, and commits that are gone.</summary>
    static async Task Older(CodeStore store, string root, Action<bool, string> check)
    {
        string settings = store.SettingsRoot;
        void Edit(Project p, Guid id, Action<JsonObject> change)
        {
            var path = Path.Combine(CodeSnapshots.Folder(settings, p.Root), "manifests", id.ToString("N") + ".json");
            var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject(); change(json); File.WriteAllText(path, json.ToJsonString());
        }
        void Old(JsonObject json) { foreach (var name in new[] { "LeftOut", "Stopped", "Began", "Compared", "Lost" }) json.Remove(name); foreach (var file in json["Files"]!.AsArray()) foreach (var name in new[] { "BaseLost", "Blob" }) file!.AsObject().Remove(name); }

        // A session saved by 2.38.2: its snapshots noted nothing.
        var hidden = new Project(store, root, "saved-before");
        hidden.Write("app.cs", "one\n"); hidden.Commit("first"); hidden.Write(".gitignore", "local.db\n"); hidden.Commit("second"); hidden.Write("local.db", "my data");
        File.SetCreationTimeUtc(hidden.At("local.db"), DateTime.UtcNow.AddDays(-1));
        var a = CodeSnapshots.Capture(settings, hidden.Root);
        await Task.Delay(50);
        hidden.Write(".gitignore", "\n"); hidden.Write("made.txt", "by the run\n");
        var b = CodeSnapshots.Capture(settings, hidden.Root);
        Edit(hidden, a.Id, Old); Edit(hidden, b.Id, Old);
        var undone = CodeSnapshots.Restore(settings, hidden.Root, b.Id, a.Id);
        check(hidden.Read("local.db") == "my data" && hidden.Read("made.txt") == "<none>" && hidden.Read(".gitignore") == "local.db\n", "an old snapshot: a file older than it is not deleted, one made since is: " + undone);

        var moved = new Project(store, root, "saved-before-commit");
        moved.Write("a.txt", "one\n"); moved.Commit("first");
        var c = CodeSnapshots.Capture(settings, moved.Root); moved.Write("a.txt", "two\n"); moved.Write("n.txt", "new\n"); moved.Commit("second"); var d = CodeSnapshots.Capture(settings, moved.Root);
        Edit(moved, c.Id, Old); Edit(moved, d.Id, Old);
        CodeSnapshots.Restore(settings, moved.Root, d.Id, c.Id);
        check(moved.Read("a.txt") == "one\n" && moved.Read("n.txt") == "<none>", "an old pair of snapshots with a commit between them can be undone too: " + moved.Read("a.txt"));

        // The commit is gone: its files are left alone and named.
        var gone = new Project(store, root, "commit-gone");
        gone.Write("a.txt", "one\n"); gone.Commit("first");
        gone.Write("a.txt", "two\n"); gone.Write("n.txt", "new\n"); gone.Commit("second");
        var e = CodeSnapshots.Capture(settings, gone.Root); gone.Run("reset", "-q", "--hard", "HEAD~1"); gone.Write("a.txt", "three\n"); gone.Write("free.txt", "free\n"); var f = CodeSnapshots.Capture(settings, gone.Root);
        gone.Run("reflog", "expire", "--expire=now", "--expire-unreachable=now", "--all"); gone.Run("update-ref", "-d", "ORIG_HEAD"); gone.Run("gc", "-q", "--prune=now");
        var before = gone.Files();
        var lost = CodeSnapshots.Restore(settings, gone.Root, f.Id, e.Id);
        check(Differences(before, gone.Files()) == "" && lost.NotPutBack.Select(x => x.Path).Order(StringComparer.Ordinal).SequenceEqual(["a.txt", "free.txt"]) && lost.NotPutBackWords.StartsWith("a.txt (its version can't be read from Git)", StringComparison.Ordinal),
            "a version Git no longer has is not guessed: the file is left alone and named: " + Differences(before, gone.Files()) + " · " + lost.NotPutBackWords);

        // A list cut off at the file limit does not know what else was there.
        var cut = new Project(store, root, "cut-off", git: false);
        cut.Write("a.txt", "a\n"); cut.Write("z-old.txt", "was there\n"); File.SetCreationTimeUtc(cut.At("z-old.txt"), DateTime.UtcNow.AddDays(-1));
        var g = CodeSnapshots.Capture(settings, cut.Root);
        Edit(cut, g.Id, json => { var files = json["Files"]!.AsArray(); files.Remove(files.Single(x => (string)x!["Path"]! == "z-old.txt")); json["Stopped"] = true; });
        await Task.Delay(50);
        cut.Write("z-new.txt", "by the run\n");
        var h = CodeSnapshots.Capture(settings, cut.Root);
        check(CodeSnapshots.Plan(settings, cut.Root, h.Id, g.Id).Select(x => x.Path).SequenceEqual(["z-new.txt"]), "past the file limit, only a file made after the snapshot began counts as created");
        CodeSnapshots.Restore(settings, cut.Root, h.Id, g.Id);
        check(cut.Read("z-old.txt") == "was there\n" && cut.Read("z-new.txt") == "<none>", "Undo past the file limit keeps what was there");
    }
}

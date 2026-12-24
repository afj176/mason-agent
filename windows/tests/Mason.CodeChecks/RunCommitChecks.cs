using System.Text;
using System.Text.Json;
using Mason;
using Mason.Code;
using static UndoCommitChecks;

/// <summary>docs/design/review-fixes.md §3 on Windows: "Also commit after each run" holds every file the run changed, made, moved or
/// deleted, whichever tool did it, under the names Git knows, also when the project is a folder inside the repository. Every run
/// goes through the real engine with real Git.</summary>
static class RunCommitChecks
{
    static CodeAction Tool(string name, object args) => new("", name, JsonSerializer.SerializeToElement(args));
    static CodeAction Shell(string line) => Tool("run_command", new { executable = Path.Combine(Environment.SystemDirectory, "cmd.exe"), arguments = new[] { "/d", "/c", line }, directory = "." });
    static CodeAction Git(params string[] args) => Tool("run_command", new { executable = "git", arguments = args, directory = "." });
    static CodeAction See(string path) => Tool("read_file", new { path });
    static CodeAction Edit(string path, string old, string text) => Tool("edit_file", new { path, old_text = old, new_text = text });
    static CodeAction Make(string path, string content) => Tool("write_file", new { path, content });
    static CodeAction Patch(params string[] lines) => Tool("apply_patch", new { input = "*** Begin Patch\n" + string.Join("\n", lines) + "\n*** End Patch" });

    /// <summary>A model whose steps can do something of the user's first.</summary>
    sealed class Steps(params Func<CodeAction>[] steps) : ICodeModel
    {
        int step;
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct) =>
            Task.FromResult(step < steps.Length ? steps[step++]() : new CodeAction("The files are ready now.", null, default));
    }

    /// <summary>A project that is a folder inside the repository of <paramref name="outer"/>.</summary>
    static Project Inside(Project outer, string folder) { var p = new Project(outer.Store, outer.Root, folder, git: false); p.Session.CommitAfterRun = true; return p; }
    /// <summary>What the last commit holds: "A name, M name, D name".</summary>
    static string Held(Project p) => string.Join(", ", p.Run("show", "--format=", "--name-status", "--no-renames", "HEAD").Split('\n').Select(l => l.Replace('\t', ' ')));
    static string Status(Project p) => string.Join(", ", p.Run("status", "--porcelain", "--untracked-files=all").Split('\n', StringSplitOptions.RemoveEmptyEntries));
    static string InHead(Project p, string path) { try { return p.Run("show", "HEAD:" + path); } catch (Exception) { return "<none>"; } }

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "run-commit-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "sessions"), Path.Combine(root, "profile"));
        async Task Case(string name, Func<Task> body)
        {
            try { await body(); }
            catch (Exception e) { check(false, name + ": " + e.GetType().Name + " " + e.Message.ReplaceLineEndings(" ")); }
        }

        await Case("a folder inside the repository", async () =>
        {
            var outer = new Project(store, root, "inside");
            foreach (var name in new[] { "top.txt", "apps/other.txt", "apps/web/a.txt", "apps/web/old.txt", "apps/web/move.txt" }) outer.Write(name, "start\n");
            outer.Commit("start");
            outer.Write("top.txt", "mine\n"); outer.Write("apps/other.txt", "mine\n"); outer.Run("add", "apps/other.txt"); outer.Write("apps/web/mine.txt", "mine\n");
            var p = Inside(outer, "apps/web");
            await p.Do("Do the work", null, See("a.txt"), Edit("a.txt", "start", "by Mason"), Make("src\\new.txt", "new\n"), See("old.txt"), See("move.txt"),
                Patch("*** Delete File: old.txt", "*** Update File: move.txt", "*** Move to: moved.txt"), Shell("echo made> made.txt"));
            check(p.Committed?.Result == "Committed 6 files.", "a folder inside the repository: the run's files are committed: " + p.Committed?.Result);
            check(Held(outer) == "M apps/web/a.txt, A apps/web/made.txt, D apps/web/move.txt, A apps/web/moved.txt, D apps/web/old.txt, A apps/web/src/new.txt",
                "a folder inside the repository: these and no others, where they belong: " + Held(outer));
            check(Status(outer) == "M  apps/other.txt,  M top.txt, ?? apps/web/mine.txt", "a folder inside the repository: what the user changed or staged elsewhere stays so: " + Status(outer));
        });

        await Case("changed again since", async () =>
        {
            var outer = new Project(store, root, "inside-since");
            outer.Write("sub/a.txt", "start\n"); outer.Write("sub/b.txt", "start\n"); outer.Commit("start");
            var p = Inside(outer, "sub");
            await p.Do("Do the work", () => { foreach (var name in new[] { "a.txt", "b.txt", "c.txt" }) p.Write(name, p.Read(name) + "mine\n"); },
                See("a.txt"), Edit("a.txt", "start", "by Mason"), Shell("echo by a command> b.txt"), Make("c.txt", "by Mason\n"));
            check(p.Committed?.Result == "Committed 3 files." && outer.Run("ls-tree", "-r", "--name-only", "HEAD") == "sub/a.txt\nsub/b.txt\nsub/c.txt",
                "files the user changed since keep their place in the commit: " + p.Committed?.Result + " " + outer.Run("ls-tree", "-r", "--name-only", "HEAD").Replace('\n', ' '));
            check(InHead(outer, "sub/a.txt") == "by Mason" && InHead(outer, "sub/b.txt") == "by a command" && InHead(outer, "sub/c.txt") == "by Mason", "with the run's version");
            check(Status(outer) == " M sub/a.txt,  M sub/b.txt,  M sub/c.txt" && p.Read("a.txt") == "by Mason\nmine\n", "and the user's stays in the folder: " + Status(outer));
        });

        await Case("letter case of the folder", async () =>
        {
            var outer = new Project(store, root, "inside-case");
            outer.Write("Apps/Web/a.txt", "start\n"); outer.Write("Apps/Web/b.txt", "start\n"); outer.Commit("start");
            Directory.Move(outer.At("Apps"), outer.At("moving")); Directory.CreateDirectory(outer.At("apps")); Directory.Move(outer.At("moving/Web"), outer.At("apps/web")); Directory.Delete(outer.At("moving"));
            var p = Inside(outer, "apps/web");
            await p.Do("Do the work", () => p.Write("b.txt", "mine\n"), See("a.txt"), Edit("a.txt", "start", "by Mason"), See("b.txt"), Edit("b.txt", "start", "by Mason"));
            check(p.Committed?.Result == "Committed 2 files." && Held(outer) == "M Apps/Web/a.txt, M Apps/Web/b.txt", "a folder that Git writes with other letters: " + p.Committed?.Result + " " + Held(outer));
            check(Status(outer) == " M Apps/Web/b.txt", "and only the user's change is left: " + Status(outer));
        });

        await Case("an unfinished merge", async () =>
        {
            var outer = new Project(store, root, "inside-merge");
            outer.Write("top.txt", "start\n"); outer.Write("sub/a.txt", "start\n"); outer.Commit("start");
            outer.Run("checkout", "-q", "-b", "other"); outer.Write("top.txt", "theirs\n"); outer.Commit("theirs");
            outer.Run("checkout", "-q", "main"); outer.Write("top.txt", "ours\n"); outer.Commit("ours");
            try { outer.Run("merge", "-q", "other"); } catch (Exception) { }
            string head = outer.Head; var p = Inside(outer, "sub");
            await p.Do("Do the work", null, See("a.txt"), Edit("a.txt", "start", "by Mason"));
            check(p.Committed?.Result == "Not committed: a merge or rebase is not finished yet." && outer.Head == head && File.Exists(outer.At(".git/MERGE_HEAD")),
                "a merge of the repository that isn't finished is left alone from a folder inside it too: " + p.Committed?.Result);
        });

        await Case("deleted and moved", async () =>
        {
            var p = new Project(store, root, "removed"); p.Session.CommitAfterRun = true;
            p.Write("a.txt", "start\n"); p.Write("b.txt", "start\n"); p.Write("c.txt", "start\n"); p.Commit("start");
            await p.Do("Remove a and move b", null, See("a.txt"), See("b.txt"), Patch("*** Delete File: a.txt", "*** Update File: b.txt", "*** Move to: d.txt"));
            check(p.Committed?.Result == "Committed 3 files." && Held(p) == "D a.txt, D b.txt, A d.txt" && Status(p) == "", "a deleted and a moved file are in the commit and are counted: " + p.Committed?.Result + " " + Held(p) + " " + Status(p));
            await p.Do("Remove c", null, See("c.txt"), Patch("*** Delete File: c.txt"));
            check(p.Committed?.Result == "Committed 1 file." && Held(p) == "D c.txt", "a run that only deletes is committed too: " + p.Committed?.Result);
            await p.Do("Make and remove", null, Make("e.txt", "short-lived\n"), Patch("*** Delete File: e.txt"), See("d.txt"), Edit("d.txt", "start", "by Mason"));
            check(p.Committed?.Result == "Committed 1 file." && Held(p) == "M d.txt" && p.Request.Edits.Select(e => e.Path).SequenceEqual(["d.txt"]), "a file made and removed in one run is no change: " + p.Committed?.Result);
            await p.Do("Let a helper remove it", null, Tool("delegate_task", new { task = "Remove d.txt.", files = new[] { "d.txt" } }), See("d.txt"), Patch("*** Delete File: d.txt"));
            check(p.Committed?.Result == "Committed 1 file." && Held(p) == "D d.txt", "what a helper deletes is in the commit: " + p.Committed?.Result);
            check(p.Session.Helpers.Last().Report?.FilesChanged.Any(f => f.Path == "d.txt" && f.Removed == 1) == true && CodeRewind.LatestUndoable(p.Session) is { } turn && CodeRewind.Undo(store, p.Session, turn.Id).Created == 1 && p.Read("d.txt") == "by Mason\n",
                "and in its report, and Undo brings it back");
        });

        await Case("added although it is ignored", async () =>
        {
            var p = new Project(store, root, "ignored"); p.Session.CommitAfterRun = true;
            p.Write(".gitignore", "dist/\n"); p.Write("a.txt", "start\n"); p.Commit("start");
            await p.Do("Build it and add the result", null, See("a.txt"), Edit("a.txt", "start", "by Mason"), Shell("mkdir dist& echo built> dist\\out.txt& echo left> dist\\log.txt"), Git("add", "--force", "dist/out.txt"), Shell("echo again>> dist\\out.txt"));
            check(p.Committed?.Result == "Committed 2 files." && Held(p) == "M a.txt, A dist/out.txt" && InHead(p, "dist/out.txt") == "built\nagain" && Status(p) == "", "a file the run added although it is ignored is in the commit, others there are not: " + p.Committed?.Result + " " + Held(p) + " · " + Status(p));
        });

        await Case("pictures that Git LFS keeps", async () =>
        {
            // The repository holds a pointer that names the picture. Without running the filter, Git takes the picture for a changed one.
            static string Pointer(string picture) => "version https://git-lfs.github.com/spec/v1\noid sha256:" + CodeProtocol.Hash(Encoding.UTF8.GetBytes(picture)) + "\nsize " + picture.Length + "\n";
            const string picture = "one picture\n", another = "another picture\n";
            foreach (var folder in new[] { "", "art/" })
            {
                var outer = new Project(store, root, "lfs" + folder.Length); var what = folder == "" ? "pictures of Git LFS" : "pictures of Git LFS in a folder of the repository";
                // Git LFS need not be on this PC: the checks take away its programs and write its pointers.
                foreach (var kind in new[] { "clean", "smudge", "process" }) outer.Run("config", "filter.lfs." + kind, "");
                outer.Run("config", "filter.lfs.required", "false");
                outer.Write(".gitattributes", "*.png filter=lfs -text\n"); foreach (int i in new[] { 1, 2, 3, 4 }) outer.Write(folder + i + ".png", Pointer(picture));
                outer.Commit("pictures");
                foreach (int i in new[] { 1, 2 }) outer.Write(folder + i + ".png", picture);
                outer.Write(folder + "3.png", "mine\n");
                outer.Write(folder + "4.png", Pointer(another)); outer.Run("add", folder + "4.png"); outer.Write(folder + "4.png", another);
                var p = folder == "" ? outer : Inside(outer, "art"); p.Session.CommitAfterRun = true;
                await p.Do("Draw them anew", null, Shell("for %i in (1 2 3 4) do @echo drawn> %i.png"));
                check(p.Committed?.Result == "Committed 2 files. 3.png and 4.png stay out: they had other uncommitted changes." && Held(outer) == "M " + folder + "1.png, M " + folder + "2.png",
                    what + ": the ones nobody changed are committed, one the user changed or staged is not: " + p.Committed?.Result + " · " + Held(outer));
            }
        });

        await Case("a helper's work", async () =>
        {
            var p = new Project(store, root, "helper");
            p.Write("a.txt", "start\n"); p.Write("b.txt", "start\n"); p.Commit("start"); string start = p.Head;
            // Switched on for every session on this PC, so the helper's own session finds it on too.
            CodeChangesSettings.Write(store.SettingsRoot, new(CodeChangesSettings.Review, true)); p.Session.CommitAfterRun = true;
            try
            {
                await p.Do("Let a helper do it", null, Tool("delegate_task", new { task = "Change both files.", files = new[] { "a.txt", "b.txt" } }),
                    See("a.txt"), Edit("a.txt", "start", "by a helper"), See("b.txt"), Edit("b.txt", "start", "by a helper"), Shell("echo formatted>> b.txt"), Shell("echo made> made.txt"));
            }
            finally { CodeChangesSettings.Write(store.SettingsRoot, new(CodeChangesSettings.Review, false)); }
            check(p.Committed?.Result == "Committed 3 files." && p.Run("rev-list", "--count", start + "..HEAD") == "1", "a run with a helper is one commit: " + p.Committed?.Result + " " + p.Commits.Replace('\n', '|'));
            check(Held(p) == "M a.txt, M b.txt, A made.txt" && InHead(p, "b.txt") == "by a helper\nformatted" && Status(p) == "", "with what the helper's edits and commands made: " + Held(p) + " · " + Status(p));
            check(p.Request.CommandPaths?.SequenceEqual(["b.txt", "made.txt"]) == true, "and the request names what commands changed: " + string.Join(", ", p.Request.CommandPaths ?? []));

            // The user goes on working while the helper does, in files it has nothing to do with.
            var model = new Steps(() => Tool("delegate_task", new { task = "Change a.txt.", files = new[] { "a.txt" } }), () => See("a.txt"), () => { p.Write("b.txt", "mine\n"); return Edit("a.txt", "helper", "helper again"); },
                () => { p.Write("mine.txt", "mine\n"); return Shell("echo more> more.txt"); }, () => { p.Write("later.txt", "mine\n"); return See("a.txt"); });
            await new CodeEngine(store, model, (_, _) => Task.FromResult(true), () => { }).Run(p.Session, "Again", default);
            check(p.Committed?.Result == "Committed 2 files." && Held(p) == "M a.txt, A more.txt" && Status(p) == " M b.txt, ?? later.txt, ?? mine.txt",
                "what the user does meanwhile is not committed: " + p.Session.State + " " + p.Committed?.Result + " " + Held(p) + " · " + Status(p));
        });

        await Case("a hook that formats", async () =>
        {
            var p = new Project(store, root, "hook"); p.Session.CommitAfterRun = true;
            p.Write("a.txt", "start\n"); p.Write("b.txt", "start\n");
            p.Write(".mason/hooks.json", """{"hooks":{"PostToolUse":[{"matcher":"edit_file","hooks":[{"type":"command","command":"echo formatted>> a.txt"}]}]}}""");
            p.Write("mason.workflows.json", JsonSerializer.Serialize(new { version = 1, workflows = new { tests = new { executable = "cmd.exe", arguments = new[] { "/d", "/c", "echo checked" }, beforeVerify = true } } }));
            p.Commit("start"); CodeTrust.Trust(store.SettingsRoot, p.Root);
            await p.Do("Do the work", null, See("a.txt"), Edit("a.txt", "start", "by Mason"));
            check(p.Session.Verification == "Project verification passed" && p.Committed?.Result == "Committed 1 file." && InHead(p, "a.txt") == "by Mason\nformatted" && Status(p) == "",
                "a file is committed as a hook left it, after the project's check: " + p.Session.Verification + " · " + p.Committed?.Result + " " + InHead(p, "a.txt").Replace('\n', '|') + " · " + Status(p));
            await p.Do("More of it", () => p.Write("a.txt", "mine\n"), See("b.txt"), Edit("b.txt", "start", "by Mason"));
            check(p.Committed?.Result != "Committed 2 files." && InHead(p, "a.txt") == "by Mason\nformatted" && p.Read("a.txt") == "mine\n", "what the user makes of it later is not: " + p.Session.Verification + " · " + p.Committed?.Result + " · " + Status(p));
        });

        await Case("Git's names", async () =>
        {
            var p = new Project(store, root, "names"); p.Session.CommitAfterRun = true;
            foreach (var name in new[] { "Readme.md", "Old.txt", "Notes.txt", "Other.txt" }) p.Write(name, "start of " + name + "\n"); p.Commit("start");
            await p.Do("Do the work", () => p.Write("Readme.md", p.Read("Readme.md") + "mine\n"), See("README.md"), Edit("README.md", "start", "by Mason"), See("old.txt"), Patch("*** Delete File: old.txt"),
                Git("mv", "Notes.txt", "notes.txt"), See("notes.txt"), Edit("notes.txt", "start", "by Mason"), See("OTHER.txt"), Edit("OTHER.txt", "start", "by Mason"));
            check(p.Run("ls-tree", "-r", "--name-only", "HEAD") == "Other.txt\nReadme.md\nnotes.txt", "each file is committed once, under the name Git has: " + p.Run("ls-tree", "-r", "--name-only", "HEAD").Replace('\n', ' ') + " · " + p.Committed?.Result);
            check(InHead(p, "Readme.md") == "by Mason of Readme.md" && InHead(p, "notes.txt") == "by Mason of Notes.txt" && InHead(p, "Other.txt") == "by Mason of Other.txt" && Status(p) == " M Readme.md", "in the run's version, and only the user's change is left: " + Status(p));
        });

        await Case("the executable bit", async () =>
        {
            var p = new Project(store, root, "modes"); p.Session.CommitAfterRun = true;
            p.Write("run.sh", "start\n"); p.Write("go.sh", "start\n"); p.Commit("start"); p.Run("update-index", "--chmod=+x", "run.sh", "go.sh"); p.Run("commit", "-q", "-m", "make them run");
            await p.Do("Do the work", () => p.Write("run.sh", "mine\n"), See("run.sh"), Edit("run.sh", "start", "by Mason"), See("go.sh"), Edit("go.sh", "start", "by Mason"), Make("new.sh", "new\n"), Git("add", "--chmod=+x", "new.sh"), Make("plain.sh", "plain\n"));
            var modes = string.Join(", ", p.Run("ls-tree", "-r", "HEAD").Split('\n').Select(l => l[..6] + " " + l[(l.IndexOf('\t') + 1)..]));
            check(modes == "100755 go.sh, 100755 new.sh, 100644 plain.sh, 100755 run.sh", "a file that can be run stays one: " + modes);
            check(Status(p) == " M run.sh" && InHead(p, "run.sh") == "by Mason", "and nothing is left staged: " + Status(p));
        });

        await Case("a byte order mark", async () =>
        {
            var p = new Project(store, root, "mark"); p.Session.CommitAfterRun = true;
            byte[] mark = [0xEF, 0xBB, 0xBF]; File.WriteAllBytes(p.At("a.txt"), [.. mark, .. Encoding.UTF8.GetBytes("start\r\n")]); p.Commit("start");
            await p.Do("Do the work", () => p.Write("a.txt", "mine\n"), See("a.txt"), Edit("a.txt", "start", "by Mason"));
            p.Run("cat-file", "blob", "HEAD:a.txt"); File.Delete(p.At("a.txt")); p.Run("checkout", "--", "a.txt");
            check(File.ReadAllBytes(p.At("a.txt")).SequenceEqual([.. mark, .. Encoding.UTF8.GetBytes("by Mason\r\n")]), "the run's version is committed byte for byte, with its mark and line endings");
        });

        await Case("another Git program", async () =>
        {
            var p = new Project(store, root, "locked"); p.Session.CommitAfterRun = true;
            p.Write("a.txt", "start\n"); p.Commit("start"); string head = p.Head, locked = p.At(".git/index.lock"), branch = p.At(".git/refs/heads/main");
            foreach (var (wait, said, status) in new[] { (1000, "Committed 1 file.", ""), (60_000, "Committed 1 file. Another Git program kept Mason from updating what is staged. Run git reset when it is done.", "MM a.txt") })
            {
                using var stop = new CancellationTokenSource(); head = p.Head;
                // It begins right after the commit is made.
                var other = Task.Run(async () =>
                {
                    while (!stop.IsCancellationRequested) { try { if (File.ReadAllText(branch).Trim() != head) { File.WriteAllText(locked, ""); break; } } catch (IOException) { } await Task.Delay(1); }
                    try { await Task.Delay(wait, stop.Token); } catch (OperationCanceledException) { }
                    File.Delete(locked);
                });
                await p.Do("Do the work", null, See("a.txt"), Edit("a.txt", "\n", ".\n"));
                stop.Cancel(); await other;
                check(p.Committed is { State: "Completed" } made && made.Result == said && InHead(p, "a.txt") == p.Read("a.txt").Trim() && Status(p) == status, "a commit that is made says so, whatever comes after it: " + p.Committed?.State + " " + p.Committed?.Result + " " + Status(p));
            }
            p.Run("reset", "-q"); head = p.Head; File.WriteAllText(locked, "");
            await p.Do("More of it", null, See("a.txt"), Edit("a.txt", "start", "start again"));
            File.Delete(locked);
            check(p.Committed?.Result == "Not committed: another Git program is working in this repository." && p.Head == head, "while another Git program works in the repository nothing is committed: " + p.Committed?.State + " " + p.Committed?.Result);
            // This one is soon done, and a file is saved while Mason waits for it.
            p.Commit("so far"); Task? soon = null;
            await ScriptedRun.Do(p, "Once more", See("a.txt"), Edit("a.txt", "start again", "by Mason"), (Action)(() =>
            {
                File.WriteAllText(locked, "");
                soon = Task.Run(async () => { while (p.Session.Activities[^1].Tool != CodeCommitStart.Tool) await Task.Delay(5); await Task.Delay(300); p.Write("a.txt", "mine\n"); await Task.Delay(300); File.Delete(locked); });
            }));
            await soon!;
            check(p.Committed?.Result == "Committed 1 file." && InHead(p, "a.txt").StartsWith("by Mason") && p.Read("a.txt") == "mine\n" && Status(p) == " M a.txt", "a file saved while Mason waits for another Git program is committed in the run's version: " + p.Committed?.Result + " " + InHead(p, "a.txt") + " · " + Status(p));
        });

        await Case("many files", async () =>
        {
            var p = new Project(store, root, "many"); p.Session.CommitAfterRun = true;
            p.Write("start.txt", "start\n"); p.Commit("start");
            await p.Do("Make many", null, Shell("for /L %i in (1,1,150) do @echo number %i> \"made %i.txt\""));
            check(p.Committed?.Result == "Committed 150 files." && Status(p) == "", "many files, with spaces in their names, are one commit: " + p.Committed?.Result);
        });

        await Others(store, root, Case, check);
    }

    /// <summary>Files with somebody else's uncommitted changes stay out of the commit and are named; what an earlier part of the request, or
    /// an earlier request of the session, left uncommitted is Mason's.</summary>
    static async Task Others(CodeStore store, string root, Func<string, Func<Task>, Task> Case, Action<bool, string> check)
    {
        Project On(string name)
        {
            var p = new Project(store, root, "others-" + name); p.Session.CommitAfterRun = true;
            foreach (var file in new[] { "a.txt", "b.txt", "c.txt", "d.txt", "e.txt" }) p.Write(file, "start\nend\n");
            p.Commit("start"); return p;
        }
        static Func<CodeAction>[] Change(string path, string old, string text) => [() => See(path), () => Edit(path, old, text)];
        // A request of these steps, then an answer; one step fewer than it has pauses it.
        static async Task Ask(Project p, string text, int? limit, params Func<CodeAction>[] steps)
        {
            p.Session.ActionLimit = limit; var engine = new CodeEngine(p.Store, new Steps(steps), (_, _) => Task.FromResult(true), () => { });
            await (text == CodeEngine.ContinueRequest ? engine.Continue(p.Session, default) : engine.Run(p.Session, text, default));
            p.Session.ActionLimit = null;
        }
        static string Said(Project p) => p.Session.CommitSaid ?? "<nothing>";

        await Case("open before the run", async () =>
        {
            var p = On("before");
            p.Write("a.txt", "start\nmine\n"); p.Write("c.txt", "start\nstaged\n"); p.Run("add", "c.txt"); p.Write("new.txt", "start\nmine\n"); p.Write("mine.txt", "mine\n");
            await p.Do("Do the work", null, See("a.txt"), Edit("a.txt", "start", "by Mason"), See("b.txt"), Edit("b.txt", "start", "by Mason"), Shell("echo by a command>> c.txt"), Make("made.txt", "made\n"));
            check(Said(p) == "Committed 2 files. a.txt and c.txt stay out: they had other uncommitted changes." && Held(p) == "M b.txt, A made.txt",
                "files with other changes stay out and are named, the rest is committed: " + Said(p) + " " + Held(p));
            check(Status(p) == " M a.txt, MM c.txt, ?? mine.txt, ?? new.txt" && p.Run("diff", "--cached", "--name-only") == "c.txt" && p.Read("a.txt") == "by Mason\nmine\n", "and stay as they are, staged or not: " + Status(p));
            check(p.Session.RunStatus == Said(p) && CodeSteps.For(p.Session, 0, p.Session.Activities.Count)[^1].Label == Said(p), "the thread and the terminal say so after the result: " + p.Session.RunStatus);
            await p.Do("One of them", null, See("a.txt"), Edit("a.txt", "by Mason", "again by Mason"));
            check(Said(p) == "Not committed: a.txt had other uncommitted changes." && p.Commits.Split('\n').Length == 2, "a later request keeps it out too: " + Said(p));
            await p.Do("All of them", null, See("new.txt"), Edit("new.txt", "start", "by Mason"), See("a.txt"), Edit("a.txt", "again", "once more"), See("c.txt"), Edit("c.txt", "start", "by Mason"), See("mine.txt"), Edit("mine.txt", "mine", "ours"));
            check(Said(p) == "Not committed: a.txt, c.txt and 2 more had other uncommitted changes.", "more than three are counted: " + Said(p));
            p.Commit("mine");
            await p.Do("Now it is free", null, See("a.txt"), Edit("a.txt", "once more", "at last"));
            check(Said(p) == "Committed 1 file." && Held(p) == "M a.txt", "once it is committed it is free again: " + Said(p));
        });

        await Case("a pause", async () =>
        {
            var p = On("pause"); p.Write("d.txt", "start\nmine\n");
            await Ask(p, "Change them", 4, [.. Change("a.txt", "start", "by Mason"), () => Shell("echo by a command> b.txt"), () => Make("made.txt", "made\n"), () => See("c.txt")]);
            check(p.Session.State == "Stopped" && p.Session.CommitSaid == null && p.Commits == "start", "a paused request isn't committed: " + p.Session.State + " " + p.Session.CommitSaid);
            await Ask(p, CodeEngine.ContinueRequest, 4, [.. Change("c.txt", "start", "by Mason"), .. Change("d.txt", "start", "by Mason"), () => See("a.txt")]);
            check(p.Session.State == "Stopped" && p.Commits == "start", "nor is it at the second pause: " + p.Session.State);
            await Ask(p, CodeEngine.ContinueRequest, null, Change("a.txt", "by Mason", "again by Mason"));
            check(Said(p) == "Committed 4 files. d.txt stays out: it had other uncommitted changes." && Held(p) == "M a.txt, M b.txt, M c.txt, A made.txt" && Status(p) == " M d.txt",
                "when it is done, all of it is committed, from before the pauses too: " + Said(p) + " " + Held(p) + " · " + Status(p));
            check(p.Session.Turns.All(t => t.CommitStart?.Others is null or { Count: 0 } || t.CommitStart.Others.Keys.SequenceEqual(["d.txt"])), "the session keeps only the names that matter");

            p = On("pause-mine");
            await Ask(p, "Change them", 4, [.. Change("a.txt", "start", "by Mason"), .. Change("b.txt", "start", "by Mason"), () => See("c.txt")]);
            p.Write("a.txt", p.Read("a.txt") + "mine\n"); p.Write("c.txt", "start\nmine\n");
            await Ask(p, CodeEngine.ContinueRequest, null, [.. Change("a.txt", "by Mason", "again by Mason"), .. Change("c.txt", "start", "by Mason")]);
            check(Said(p) == "Committed 1 file. a.txt and c.txt stay out: they had other uncommitted changes." && Held(p) == "M b.txt", "what you change during a pause is yours: " + Said(p));

            p = On("pause-nothing-more");
            await Ask(p, "Change it", 2, [.. Change("a.txt", "start", "by Mason"), () => See("b.txt")]);
            await Ask(p, CodeEngine.ContinueRequest, null);
            check(Said(p) == "Committed 1 file." && Held(p) == "M a.txt", "a request that had nothing left to change is committed too: " + Said(p));
        });

        await Case("a new request instead", async () =>
        {
            var p = On("again"); p.Write("c.txt", "start\nmine\n");
            await Ask(p, "Change them", 6, [.. Change("a.txt", "start", "by Mason"), .. Change("b.txt", "start", "by Mason"), .. Change("c.txt", "start", "by Mason"), () => See("d.txt")]);
            p.Write("b.txt", p.Read("b.txt") + "mine\n");
            await Ask(p, "Something else", null, [.. Change("a.txt", "by Mason", "again by Mason"), .. Change("b.txt", "by Mason", "again by Mason"), .. Change("c.txt", "by Mason", "again by Mason"), .. Change("d.txt", "start", "by Mason")]);
            check(Said(p) == "Committed 2 files. b.txt and c.txt stay out: they had other uncommitted changes." && Held(p) == "M a.txt, M d.txt",
                "what a stopped request left is Mason's, but not what you had changed before it or since: " + Said(p) + " " + Held(p));
        });

        await Case("the model commits", async () =>
        {
            var p = On("taken"); p.Write("a.txt", "start\nmine\n"); p.Write("b.txt", "start\nstaged\n"); p.Run("add", "b.txt"); p.Write("b.txt", "start\nstaged\nmine\n");
            await p.Do("Commit and go on", null, Git("commit", "-q", "-a", "-m", "by the model"), See("a.txt"), Edit("a.txt", "start", "by Mason"), See("b.txt"), Edit("b.txt", "start", "by Mason"));
            check(Said(p) == "Committed 1 file. b.txt stays out: it had other uncommitted changes." && Held(p) == "M a.txt", "your change that the model committed is out of the way, unless part of the file may be left: " + Said(p));
            p = On("not-taken"); p.Write("a.txt", "start\nmine\n");
            await p.Do("Commit another and go on", null, See("b.txt"), Edit("b.txt", "start", "by Mason"), Git("add", "b.txt"), Git("commit", "-q", "-m", "by the model"), See("a.txt"), Edit("a.txt", "start", "by Mason"));
            check(Said(p) == "Not committed: a.txt had other uncommitted changes.", "a commit without it changes nothing: " + Said(p));
        });

        await Case("saved while it works", async () =>
        {
            var p = On("during");
            await Ask(p, "Do the work", null, [() => See("a.txt"), () => { p.Write("b.txt", "start\nmine\n"); return Edit("a.txt", "start", "by Mason"); }, .. Change("b.txt", "start", "by Mason"),
                () => { p.Write("c.txt", "start\nmine\n"); return Shell("echo by a command>> c.txt"); }, () => Git("add", "c.txt"), () => Git("commit", "-q", "-m", "by the model"), () => { p.Write("c.txt", p.Read("c.txt") + "more of mine\n"); return See("c.txt"); },
                () => Edit("c.txt", "start", "by Mason"), .. Change("d.txt", "start", "by Mason"), () => { p.Write("d.txt", p.Read("d.txt") + "mine\n"); return See("a.txt"); }]);
            check(Said(p) == "Committed 2 files. b.txt and c.txt stay out: they had other uncommitted changes." && Held(p) == "M a.txt, M d.txt" && InHead(p, "d.txt") == "by Mason\nend",
                "what you save before a step of the run changes the file stays out, and what you save after the last one stays in the folder: " + Said(p) + " " + Held(p));
            check(Status(p) == " M b.txt,  M c.txt,  M d.txt", "nothing of it is lost: " + Status(p));
            await Ask(p, "More", null, [.. Change("b.txt", "by Mason", "again by Mason"), .. Change("d.txt", "by Mason", "again by Mason"), .. Change("a.txt", "by Mason", "again by Mason")]);
            check(Said(p) == "Committed 1 file. b.txt and d.txt stay out: they had other uncommitted changes.", "nor does the next request take it: " + Said(p));
        });

        await Case("switched on while it works", async () =>
        {
            var p = On("switched"); p.Session.CommitAfterRun = false; p.Write("a.txt", "start\nmine\n");
            await Ask(p, "Do the work", null, [.. Change("a.txt", "start", "by Mason"), () => { p.Session.CommitAfterRun = true; return See("b.txt"); }, () => Edit("b.txt", "start", "by Mason")]);
            check(Said(p) == "Committed 1 file. a.txt stays out: it had other uncommitted changes." && Held(p) == "M b.txt", "the switch turned on while the run works: " + Said(p));
        });

        await Case("a repository the run makes", async () =>
        {
            var p = new Project(store, root, "others-init", git: false); p.Session.CommitAfterRun = true; p.Write("mine.txt", "mine\n");
            await p.Do("Make one", null, Git("init", "-q", "-b", "main"), Git("config", "user.name", "Check"), Git("config", "user.email", "check@localhost"), Git("config", "commit.gpgsign", "false"), Make("a.txt", "new\n"));
            check(Said(p) == "Committed 1 file." && Held(p) == "A a.txt", "its first commit holds the run's files: " + Said(p));
        });

        await Case("held back", async () =>
        {
            var p = On("held"); string head = p.Head;
            void Check(string command) => p.Write("mason.workflows.json", JsonSerializer.Serialize(new { version = 1, workflows = new { tests = new { executable = "cmd.exe", arguments = new[] { "/d", "/c", command }, beforeVerify = true } } }));
            Check("exit 1"); p.Commit("a check"); CodeTrust.Trust(store.SettingsRoot, p.Root); head = p.Head;
            await Ask(p, "Do the work", null, Change("a.txt", "start", "by Mason"));
            check(Said(p) == "Not committed: the project's check did not pass." && p.Head == head && p.Session.Verification == "Project verification failed", "a check that fails holds the commit back: " + Said(p) + " · " + p.Session.Verification);
            Check("echo changed> during.txt"); p.Commit("another"); head = p.Head;
            await Ask(p, "Do the work", null, Change("b.txt", "start", "by Mason"));
            check(Said(p) == "Not committed: files changed after the project's check." && p.Head == head, "so does one that changes files: " + Said(p) + " · " + p.Session.Verification);
            Check("exit 0"); p.Commit("a third"); CodeTrust.Forget(store.SettingsRoot, p.Root); head = p.Head;
            await Ask(p, "Do the work", null, Change("c.txt", "start", "by Mason"));
            check(Said(p) == "Not committed: the project's check was not run." && p.Head == head, "and one that wasn't run: " + Said(p) + " · " + p.Session.Verification);
            var q = On("json");
            await Ask(q, "Do the work", null, () => Make("broken.json", "{"));
            check(Said(q) == "Not committed: a JSON file the run changed can't be read." && q.Commits == "start", "and a JSON file it broke: " + Said(q));
        });

        await Case("Git refuses", async () =>
        {
            var p = On("refused"); var hooks = Directory.CreateDirectory(Path.Combine(root, "refusing hooks")).FullName;
            File.WriteAllText(Path.Combine(hooks, "pre-commit"), "#!/bin/sh\necho 'looking at the files' >&2\necho 'the ticket number is missing' >&2\nexit 1\n");
            var before = Environment.GetEnvironmentVariable("GIT_CONFIG_GLOBAL"); var own = Path.Combine(root, "own-git-settings"); File.WriteAllText(own, "[core]\n\thooksPath = " + hooks.Replace('\\', '/') + "\n");
            Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", own);
            try { await Ask(p, "Do the work", null, Change("a.txt", "start", "by Mason")); } finally { Environment.SetEnvironmentVariable("GIT_CONFIG_GLOBAL", before); }
            check(Said(p) == "Couldn't commit: the ticket number is missing" && p.Commits == "start" && p.Session.State == "Completed", "when Git or a hook of yours refuses, its last word is the reason: " + Said(p));
        });
    }
}

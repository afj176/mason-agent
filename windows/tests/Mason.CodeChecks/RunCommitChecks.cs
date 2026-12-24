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
        });

        await Case("many files", async () =>
        {
            var p = new Project(store, root, "many"); p.Session.CommitAfterRun = true;
            p.Write("start.txt", "start\n"); p.Commit("start");
            await p.Do("Make many", null, Shell("for /L %i in (1,1,150) do @echo number %i> \"made %i.txt\""));
            check(p.Committed?.Result == "Committed 150 files." && Status(p) == "", "many files, with spaces in their names, are one commit: " + p.Committed?.Result);
        });
    }
}

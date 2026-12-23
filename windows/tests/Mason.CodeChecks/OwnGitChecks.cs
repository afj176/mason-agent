using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mason.Code;

/// <summary>docs/design/review-fixes.md §4 on Windows: the Git calls Mason makes for itself start none of the programs a repository
/// names (hooks, file monitor, filters, diff and text conversion programs), and Git LFS files show as they are.</summary>
static class OwnGitChecks
{
    static CodeAction Tool(string name, object args) => new("", name, JsonSerializer.SerializeToElement(args));
    sealed class Script(params CodeAction[] steps) : ICodeModel
    {
        int step;
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct) =>
            Task.FromResult(step < steps.Length ? steps[step++] : new CodeAction("The files are ready now.", null, default));
    }

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "own-git-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "sessions"), Path.Combine(root, "profile"));
        await Programs(store, root, check);
        await Lfs(store, root, check);
    }

    static readonly string[] Hooks = ["pre-commit", "prepare-commit-msg", "commit-msg", "post-commit", "post-checkout", "post-index-change", "reference-transaction", "post-rewrite", "pre-auto-gc"];

    /// <summary>Sets up one of every program a .git/config can name. Each writes its name into <paramref name="ran"/>.</summary>
    static void Arm(UndoCommitChecks.Project p, string ran, string prefix = "")
    {
        var script = Path.Combine(Path.GetDirectoryName(ran)!, "mark.sh").Replace('\\', '/');
        if (!File.Exists(script)) File.WriteAllText(script, "#!/bin/sh\necho \"$1\" >> '" + ran.Replace('\\', '/') + "'\ncat\n");
        string Do(string name) => "sh '" + script + "' " + prefix + name;
        p.Write(".githooks/x", ""); File.Delete(p.At(".githooks/x"));
        foreach (var hook in Hooks) File.WriteAllText(Path.Combine(p.Root, ".git", "hooks", hook), "#!/bin/sh\necho " + prefix + "hook-" + hook + " >> '" + ran.Replace('\\', '/') + "'\n");
        var git = Path.Combine(p.Root, ".git");
        File.AppendAllText(Path.Combine(git, "config"), string.Join("\n",
        [
            "", "[core]", "\tfsmonitor = " + Do("fsmonitor"), "\tpager = " + Do("pager"), "\teditor = " + Do("editor"), "\tsshCommand = " + Do("ssh"),
            "[credential]", "\thelper = " + Do("credential"),
            "[filter \"a=b\"]", "\tclean = " + Do("clean-a=b"), "\tsmudge = " + Do("smudge-a=b"), "\trequired = true",
            "[filter \"p.q r\"]", "\tprocess = " + Do("process"),
            "[diff]", "\texternal = " + Do("external-diff"),
            "[diff \"evil\"]", "\ttextconv = " + Do("textconv"), "\tcommand = " + Do("diff-command"),
            "[hook \"in config\"]", "\tcommand = " + Do("hook-in-config"), .. Hooks.Select(h => "\tevent = " + h),
            "[include]", "\tpath = more.config", "[extensions]", "\tworktreeConfig = true", ""
        ]));
        File.WriteAllText(Path.Combine(git, "more.config"), "[filter \"included\"]\n\tclean = " + Do("clean-included") + "\n\tsmudge = " + Do("smudge-included") + "\n");
        File.WriteAllText(Path.Combine(git, "config.worktree"), "[filter \"work\"]\n\tclean = " + Do("clean-work") + "\n\tsmudge = " + Do("smudge-work") + "\n");
    }

    const string Attributes = "*.ab filter=a=b\n*.inc filter=included\n*.work filter=work\n*.txt diff=evil\n";

    static async Task Programs(CodeStore store, string root, Action<bool, string> check)
    {
        var ran = Path.Combine(root, "ran.txt");
        string Ran() { if (!File.Exists(ran)) return ""; var said = string.Join(", ", File.ReadAllLines(ran).Distinct()); File.Delete(ran); return said; }
        var p = new UndoCommitChecks.Project(store, root, "armed");
        p.Write(".gitattributes", Attributes);
        foreach (var name in new[] { "a.ab", "b.inc", "c.work", "d.txt" }) p.Write(name, "one\ntwo\nthree\n");
        var sub = new UndoCommitChecks.Project(store, root, Path.Combine("armed", "sub"));
        sub.Write("s.txt", "one\n"); sub.Commit("sub");
        p.Run("add", "--", ".gitattributes", "a.ab", "b.inc", "c.work", "d.txt"); p.Run("update-index", "--add", "--cacheinfo", "160000," + sub.Head + ",sub"); p.Run("commit", "-q", "-m", "start");
        Arm(p, ran); Arm(sub, ran, "sub-");
        // The same length as before: Git then has to read a file, through its filter, to know whether it changed.
        void Change(string text) { foreach (var name in new[] { "a.ab", "b.inc", "c.work", "d.txt", "sub/s.txt" }) p.Write(name, text); p.Write("new.ab", text); }

        // The fixture does run programs when nothing holds them back: otherwise the checks below would say nothing.
        Change("one\nTWO\nthree\n");
        p.Run("status", "--porcelain"); p.Run("add", "--dry-run", "--", "a.ab"); p.Run("-c", "core.pager=cat", "diff", "--", "d.txt"); p.Run("stash", "create"); p.Run("branch", "armed");
        var armed = Ran();
        check(new[] { "fsmonitor", "clean-a=b", "clean-included", "clean-work", "sub-fsmonitor", "hook-reference-transaction" }.All(armed.Split(", ").Contains) && (armed.Contains("external-diff") || armed.Contains("diff-command")), "the test repository starts its programs in ordinary Git calls: " + armed);
        check(new[] { "filter.a=b", "filter.p.q r", "filter.included", "filter.work", "hook.in config" }.All(CodeOwnGit.Programs(p.Root).Contains) && Ran() == "", "Mason finds every filter and hook in the configuration, included and worktree files too, without running anything: " + string.Join(", ", CodeOwnGit.Programs(p.Root)));

        Change("one\nTWo\nthree\n");
        var status = await CodeGit.FullStatus(p.Root, default);
        check(status.Files.Select(f => f.Path).Order(StringComparer.Ordinal).SequenceEqual(["a.ab", "b.inc", "c.work", "d.txt", "new.ab"]) && Ran() is "" , "the status: nothing runs, and submodules are not entered: " + string.Join(", ", status.Files.Select(f => f.Path)));
        Change("one\nTwO\nthree\n");
        var changes = await CodeChangeScopes.NotCommitted(p.Root, default); var said = Ran();
        check(said == "" && changes.Single(c => c.Path == "d.txt").Before == "one\ntwo\nthree\n" && changes.Count == 5, "the Not committed list: nothing runs: " + said);

        // Undo snapshots, with a commit between them.
        Change("one\nTwo\nthree\n");
        var before = CodeSnapshots.Capture(store.SettingsRoot, p.Root); Change("one\ntWO\nthree\n"); var middle = CodeSnapshots.Capture(store.SettingsRoot, p.Root);
        said = Ran(); check(said == "" && before.Git, "undo snapshots: nothing runs: " + said);
        CodeSnapshots.Restore(store.SettingsRoot, p.Root, middle.Id, before.Id);
        p.Run("-c", "core.hooksPath=NUL", "commit", "-q", "-a", "-m", "second"); Change("one\ntwO\nthree\n"); Ran();
        var after = CodeSnapshots.Capture(store.SettingsRoot, p.Root);
        CodeSnapshots.Compare(store.SettingsRoot, p.Root, before, after);
        var undone = CodeSnapshots.Restore(store.SettingsRoot, p.Root, after.Id, before.Id); said = Ran();
        check(said == "" && p.Read("d.txt") == "one\nTwo\nthree\n" && p.Read("a.ab") == "one\nTwo\nthree\n", "Undo past a commit: nothing runs: " + said + " · " + undone);

        // A version only a filter program could produce is left alone and named, not written as the repository stores it.
        p.Run("-c", "core.hooksPath=NUL", "add", "-A"); p.Run("-c", "core.hooksPath=NUL", "commit", "-q", "-m", "third"); Ran();
        var clean = CodeSnapshots.Capture(store.SettingsRoot, p.Root); p.Write("a.ab", "another version\n"); p.Write("d.txt", "another version\n"); p.Run("-c", "core.hooksPath=NUL", "commit", "-q", "-a", "-m", "fourth"); Ran();
        var later = CodeSnapshots.Capture(store.SettingsRoot, p.Root);
        var named = CodeSnapshots.Restore(store.SettingsRoot, p.Root, later.Id, clean.Id); said = Ran();
        check(said == "" && p.Read("a.ab") == "another version\n" && p.Read("d.txt") == "one\nTwo\nthree\n" && named.NotPutBack.Select(f => f.Path).SequenceEqual(["a.ab"]) && named.NotPutBackWords == "a.ab (its version can't be read from Git)",
            "a file only its filter could bring back is left alone and named: " + named.NotPutBackWords + " · " + said);

        // Worktrees for background runs and experiments, their lists and what is copied back.
        p.Write("d.txt", "one\nmine\nthree\n"); Ran();
        var place = await CodeBackground.Prepare(p.Root, Path.Combine(root, "home"), "Look at it", sameFolder: false, default); said = Ran();
        check(said == "" && place.InWorktree && File.ReadAllText(Path.Combine(place.Workspace, "d.txt")).ReplaceLineEndings("\n") == "one\nmine\nthree\n", "a worktree for a background run: nothing runs: " + said);
        File.WriteAllText(Path.Combine(place.Workspace, "d.txt"), "one\nmine\nthree\nfour\n"); File.WriteAllText(Path.Combine(place.Workspace, "made.ab"), "made\n");
        var tasks = new LocalTasks(Path.Combine(root, "home")); var id = tasks.Register(place.Workspace, "Look at it", "model", CodePermission.ReviewEdits, place); var spec = tasks.Spec(id);
        var files = await CodeBackground.Files(spec, null, default); var applied = await CodeBackground.Apply(spec, files.Select(f => f.Path), default); said = Ran();
        check(said == "" && applied.SequenceEqual(["Applied d.txt", "Applied made.ab"]) && p.Read("made.ab") == "made\n", "listing and applying what it changed: nothing runs: " + string.Join(" | ", applied) + " · " + said);
        tasks.Update(id, tasks.Status(id) with { State = "Completed" });
        await CodeBackground.Discard(tasks, id, default); said = Ran();
        check(said == "" && !Directory.Exists(place.Workspace), "discarding it: nothing runs: " + said);

        // The model's git_status, and "Also commit after each run": the filters run for the files that are added, nothing else does.
        p.Session.CommitAfterRun = true; p.Session.Permission = CodePermission.WorkspaceEdits; p.Session.Mode = "build";
        await new CodeEngine(store, new Script(Tool("git_status", new { }), Tool("write_file", new { path = "secret.ab", content = "secret\n" })), (_, _) => Task.FromResult(true), () => { }).Run(p.Session, "Write the secret", default);
        said = Ran();
        check(said == "clean-a=b" && p.Run("show", "--name-only", "--format=", "HEAD") == "secret.ab", "a commit after a run: only the filter of the added file runs: " + said + " · " + p.Session.Activities.LastOrDefault()?.Result);
        File.Delete(ran);
        var review = await CodeDelivery.Review(new CodeWorkspace(p.Root), "main", default); said = Ran();
        check(said.Split(", ", StringSplitOptions.RemoveEmptyEntries).All(s => s.StartsWith("clean-", StringComparison.Ordinal)) && review.Patches.Length > 0, "the changes for a pull request: only filters run: " + said);
        var draft = await CodeDelivery.Draft(new CodeWorkspace(p.Root), p.Session, "main", review.Revision, "Change it", review.Patches.Select(x => x.Hunk.Id).ToArray(), default); said = Ran();
        check(said.Split(", ", StringSplitOptions.RemoveEmptyEntries).All(s => s.StartsWith("clean-", StringComparison.Ordinal)) && draft.Commit.Length >= 40, "its commit: no hook runs: " + said);

        // What the user's own environment gives Git this way stays.
        Environment.SetEnvironmentVariable("GIT_CONFIG_COUNT", "1"); Environment.SetEnvironmentVariable("GIT_CONFIG_KEY_0", "mine.setting"); Environment.SetEnvironmentVariable("GIT_CONFIG_VALUE_0", "kept");
        try
        {
            var mine = CodeOwnGit.Run(p.Root, CodeOwnGit.Programs(p.Root), ["config", "--get-regexp", @"^(mine\.|filter\.a=b\.clean)"]);
            check(mine.Text.Contains("mine.setting kept", StringComparison.Ordinal) && mine.Text.TrimEnd().EndsWith("filter.a=b.clean", StringComparison.Ordinal), "settings in the user's own environment stay, and Mason's come after them: " + mine.Text.ReplaceLineEndings(" | "));
        }
        finally { foreach (var name in new[] { "GIT_CONFIG_COUNT", "GIT_CONFIG_KEY_0", "GIT_CONFIG_VALUE_0" }) Environment.SetEnvironmentVariable(name, null); }
    }

    static async Task Lfs(CodeStore store, string root, Action<bool, string> check)
    {
        var p = new UndoCommitChecks.Project(store, root, "lfs");
        // Git LFS's own settings, with programs that must not start: the checks need no Git LFS on this PC.
        var ran = Path.Combine(root, "lfs-ran.txt");
        void Arm() { foreach (var kind in new[] { "clean", "smudge", "process" }) p.Run("config", "filter.lfs." + kind, "sh -c 'echo " + kind + " >> \"" + ran.Replace('\\', '/') + "\"; cat'"); p.Run("config", "filter.lfs.required", "true"); }
        void Commit(string message, params (string Path, string Text)[] files)
        {
            foreach (var (path, text) in files)
            {
                var bytes = Encoding.UTF8.GetBytes(text); var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
                var original = Path.Combine(p.Root, ".git", "lfs", "objects", hash[..2], hash[2..4], hash); Directory.CreateDirectory(Path.GetDirectoryName(original)!); File.WriteAllBytes(original, bytes);
                p.Write(path, "version https://git-lfs.github.com/spec/v1\noid sha256:" + hash + "\nsize " + bytes.Length + "\n");
                var id = p.Run("hash-object", "-w", "--no-filters", "--", path); p.Run("update-index", "--add", "--cacheinfo", "100644," + id + "," + path);
                p.Write(path, text);
            }
            p.Run("commit", "-q", "-m", message);
        }
        string one = string.Concat(Enumerable.Repeat("one picture ", 500)), two = string.Concat(Enumerable.Repeat("another picture ", 500));
        p.Write(".gitattributes", "*.png filter=lfs diff=lfs merge=lfs -text\n"); p.Run("add", ".gitattributes");
        Commit("start", ("a.png", one), ("art/b c.png", one + "b")); Arm();

        var status = await CodeGit.FullStatus(p.Root, default);
        check(status.Files.Length == 0 && status.Detail == "Working tree clean", "Git LFS files nobody changed do not show as changed: " + string.Join(", ", status.Files.Select(f => f.Path)));
        check((await CodeChangeScopes.NotCommitted(p.Root, default)).Count == 0, "nor in the Not committed list");
        var clean = CodeSnapshots.Capture(store.SettingsRoot, p.Root); p.Write("a.png", two);
        status = await CodeGit.FullStatus(p.Root, default);
        check(status.Files.Select(f => f.Path + f.Status).SequenceEqual(["a.png M"]), "one that did change does: " + string.Join(", ", status.Files.Select(f => f.Path + f.Status)));
        var changed = CodeSnapshots.Capture(store.SettingsRoot, p.Root);
        check(CodeSnapshots.Plan(store.SettingsRoot, p.Root, changed.Id, clean.Id).Select(c => c.Path).SequenceEqual(["a.png"]), "a snapshot sees the change, and only that");
        CodeSnapshots.Restore(store.SettingsRoot, p.Root, changed.Id, clean.Id);
        check(p.Read("a.png") == one && !File.Exists(ran), "Undo puts the picture back, not its pointer");

        // The run commits the new picture.
        foreach (var kind in new[] { "clean", "smudge", "process", "required" }) p.Run("config", "--unset", "filter.lfs." + kind);
        var began = CodeSnapshots.Capture(store.SettingsRoot, p.Root); Commit("second", ("a.png", two)); Arm(); var ended = CodeSnapshots.Capture(store.SettingsRoot, p.Root);
        var undone = CodeSnapshots.Restore(store.SettingsRoot, p.Root, ended.Id, began.Id);
        check(p.Read("a.png") == one && !File.Exists(ran), "Undo past a commit puts the picture back: " + undone + " " + p.Read("a.png")[..20]);
        CodeSnapshots.Restore(store.SettingsRoot, p.Root, began.Id, ended.Id);
        check(p.Read("a.png") == two, "and Redo brings the new one again");

        // A background run works with the pictures themselves, and one it changed is copied back whole.
        var place = await CodeBackground.Prepare(p.Root, Path.Combine(root, "lfs-home"), "Draw it", sameFolder: false, default);
        string There(string path) => File.ReadAllText(Path.Combine(place.Workspace, path));
        check(There("a.png") == two && There("art/b c.png") == one + "b", "a worktree has the pictures, not their pointers: " + There("a.png")[..20]);
        check((await CodeExperiment.Changed(new CodeWorkspace(place.Workspace), place.Origin!, default)).Length == 0, "and none of them shows as changed by the run");
        File.WriteAllText(Path.Combine(place.Workspace, "a.png"), "drawn by the run"); File.WriteAllText(Path.Combine(place.Workspace, "art", "b c.png"), "drawn too"); p.Write("art/b c.png", "changed by me");
        var spec = new LocalTaskSpec(Guid.NewGuid(), place.Workspace, "Draw it", "", "model", CodePermission.WorkspaceEdits, Project: p.Root, Branch: place.Branch, Origin: place.Origin);
        var said = await CodeBackground.Apply(spec, ["a.png", "art/b c.png"], default);
        check(said.SequenceEqual(["Applied a.png", "Not applied: art/b c.png changed in the project since, so its changes do not fit and nothing was changed."]) && p.Read("a.png") == "drawn by the run" && p.Read("art/b c.png") == "changed by me" && !File.Exists(ran),
            "a picture the run changed is copied back, one the user changed since is not: " + string.Join(" | ", said));
    }
}

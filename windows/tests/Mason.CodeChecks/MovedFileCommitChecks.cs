using Mason;
using Mason.Code;
using static ScriptedRun;
using static UndoCommitChecks;

/// <summary>docs/design/review-fixes.md §3 on Windows: a file with somebody else's uncommitted changes that the run moves stays out of the
/// commit after it under its new name too, whichever way it got that name, and is named. Every run goes through the real engine with
/// real Git.</summary>
static class MovedFileCommitChecks
{
    static string Said(Project p) => p.Session.CommitSaid ?? "<nothing>";
    static string Held(Project p) => string.Join(", ", p.Run("show", "--format=", "--name-status", "--no-renames", "HEAD").Split('\n').Select(l => l.Replace('\t', ' ')));
    static string Status(Project p) => string.Join(", ", p.Run("status", "--porcelain", "--no-renames", "--untracked-files=all").Split('\n', StringSplitOptions.RemoveEmptyEntries));
    /// <summary>A command that adds a line to each of these files.</summary>
    static CodeAction Add(string text, params string[] names) => Shell(string.Join("& ", names.Select(n => "echo " + text + ">> " + n + ".txt")));

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "moved-file-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "sessions"), Path.Combine(root, "profile"));
        async Task Case(string name, Func<Task> body)
        {
            try { await body(); }
            catch (Exception e) { check(false, name + ": " + e.GetType().Name + " " + e.Message.ReplaceLineEndings(" ")); }
        }
        Project On(string name)
        {
            var p = new Project(store, root, name); p.Session.CommitAfterRun = true;
            foreach (var file in new[] { "a", "b", "c", "d" }) p.Write(file + ".txt", file + "\nend\n");
            p.Commit("start"); return p;
        }
        const string both = "Not committed: a.txt and moved.txt had other uncommitted changes.";

        foreach (var (way, steps) in new (string, object[])[]
        {
            ("move", [Shell("move a.txt moved.txt"), Add("more", "moved")]),
            ("git mv", [Git("mv", "a.txt", "moved.txt"), Add("more", "moved")]),
            ("apply_patch", [See("a.txt"), Patch("*** Update File: a.txt", "*** Move to: moved.txt", "@@", "-a", "+by Mason")]),
            ("a new file and one deleted", [See("a.txt"), Make("moved.txt", "a\nmine\nmine too\nand more\n"), Patch("*** Delete File: a.txt")]),
            ("one deleted and a new file", [See("a.txt"), Edit("a.txt", "a\n", "by Mason\n"), Shell("del a.txt"), Make("moved.txt", "by Mason\nmine\nmine too\n")])
        })
            await Case(way, async () =>
            {
                var p = On("way-" + way.Replace(' ', '-')); p.Write("a.txt", "a\nmine\nmine too\n"); p.Write("notes.txt", "mine\n");
                await Do(p, "Move them", [.. steps, Shell("move notes.txt kept.txt& move b.txt other.txt"), Add("more", "kept", "other", "new")]);
                check(Said(p) == "Committed 3 files. a.txt, kept.txt and moved.txt stay out: they had other uncommitted changes." && Held(p) == "D b.txt, A new.txt, A other.txt",
                    way + ": a file with your changes stays out under its new name too, and is named: " + Said(p) + " " + Held(p));
                check(p.Read("moved.txt").Contains("mine\nmine too\n", StringComparison.Ordinal) && Status(p).Contains("kept.txt", StringComparison.Ordinal) && Status(p).Contains("moved.txt", StringComparison.Ordinal), way + ": it is where the run put it, uncommitted: " + Status(p));
                await Do(p, "And again", Add("again", "moved", "kept", "new"));
                check(Said(p) == "Committed 1 file. kept.txt and moved.txt stay out: they had other uncommitted changes." && Held(p) == "M new.txt", way + ": nor does the next request take it: " + Said(p) + " " + Held(p));
            });

        await Case("a commit of the run's own", async () =>
        {
            var p = On("taken"); p.Write("a.txt", "a\nmine\n");
            await Do(p, "Move it", Shell("move a.txt moved.txt& git add moved.txt& git commit -q -m \"by the model\""), Add("more", "moved", "b"));
            check(Said(p) == "Committed 2 files. a.txt stays out: it had other uncommitted changes." && Held(p) == "M b.txt, M moved.txt", "once the run has committed it there, it is the run's: " + Said(p) + " " + Held(p));
            p = On("not-taken"); p.Write("a.txt", "a\nmine\n");
            await Do(p, "Move it", Shell("move a.txt moved.txt& git commit -q -a -m \"by the model\""), Add("more", "moved", "b"));
            check(Said(p) == "Committed 1 file. moved.txt stays out: it had other uncommitted changes." && Held(p) == "M b.txt", "a commit that only holds that the old one is gone frees nothing: " + Said(p) + " " + Held(p));
        });

        await Case("saved while it works", async () =>
        {
            var p = On("saved"); p.Write("c.txt", "c\nmine at first\nand this\n");
            await Do(p, "Move them", See("a.txt"), () => { p.Write("a.txt", "a\nmine\nmine too\n"); p.Write("c.txt", "c\nmine at last\nand that\n"); }, Shell("move a.txt moved.txt& move c.txt sub.txt"), Add("more", "b"));
            check(Said(p) == "Committed 1 file. a.txt, c.txt and 2 more stay out: they had other uncommitted changes." && Held(p) == "M b.txt", "what you saved while the run worked, before it moved the file: " + Said(p) + " " + Held(p));
        });

        await Case("another file", async () =>
        {
            var p = On("another"); p.Write("a.txt", "a\nmine\nmine too\nand this\nend\n");
            await Do(p, "Replace it", See("a.txt"), Patch("*** Delete File: a.txt"), Make("summary.txt", "a\nend\nby Mason\n"), Shell("copy d.txt d2.txt"));
            check(Said(p) == "Committed 2 files. a.txt stays out: it had other uncommitted changes." && Held(p) == "A d2.txt, A summary.txt", "a new file with fewer of the lines is another one, and so is a copy of a file without your changes: " + Said(p) + " " + Held(p));
        });

        await Case("a folder", async () =>
        {
            var p = On("folder"); foreach (var name in new[] { "src/a.txt", "src/b.txt", "src/deep/c.txt" }) p.Write(name, "one\ntwo\nthree " + name + "\n"); p.Commit("more");
            p.Write("src/b.txt", p.Read("src/b.txt") + "mine\n"); File.WriteAllBytes(p.At("src/image.bin"), [1, 0, 2, 10, 3]);
            await Do(p, "Rename the folder", Shell("move src lib"));
            check(Said(p) == "Committed 4 files. lib/b.txt, lib/image.bin and src/b.txt stay out: they had other uncommitted changes." && Held(p) == "A lib/a.txt, A lib/deep/c.txt, D src/a.txt, D src/deep/c.txt",
                "in a folder that the run renames only the files with your changes stay out, one that is no text too: " + Said(p) + " " + Held(p));
        });

        await Case("other line endings", async () =>
        {
            var p = On("endings"); p.Write("a.txt", "\uFEFFa\r\nmine\r\nmine too\r\n");
            await Do(p, "Move it", See("a.txt"), Make("moved.txt", "a\nmine\nmine too\n"), Patch("*** Delete File: a.txt"));
            check(Said(p) == both, "a file written anew with other line endings is still the one with your changes: " + Said(p));
        });

        await Case("a pause", async () =>
        {
            async Task Paused(Project p, params CodeAction[] steps)
            {
                p.Session.ActionLimit = steps.Length - 1; int first = p.Session.Turns.Count;
                await new CodeEngine(store, new Script(steps[..^1]), (_, _) => Task.FromResult(true), () => { }).Run(p.Session, "Move it", default);
                if (p.Session.State != "Stopped" || p.Session.Turns.Count == first) throw new Exception("The request did not pause: " + p.Session.State + " · " + p.Session.Detail);
                p.Session.ActionLimit = null;
                await new CodeEngine(store, new Script(steps[^1]), (_, _) => Task.FromResult(true), () => { }).Continue(p.Session, default);
            }
            var p = On("pause-between"); p.Write("a.txt", "a\nmine\n");
            await Paused(p, Shell("copy a.txt moved.txt"), See("b.txt"), Shell("del a.txt"));
            check(Said(p) == both, "copied before a pause and deleted after it: " + Said(p));
            p = On("pause-after"); p.Write("a.txt", "a\nmine\n");
            await Paused(p, See("a.txt"), Patch("*** Update File: a.txt", "*** Move to: moved.txt"), Add("more", "moved"));
            check(Said(p) == both, "moved before a pause and changed after it: " + Said(p));
            p = On("pause-before"); p.Write("a.txt", "a\nmine\n");
            await Paused(p, See("a.txt"), Edit("a.txt", "a\n", "by Mason\n"), Git("mv", "a.txt", "moved.txt"));
            check(Said(p) == both, "changed before a pause and moved after it: " + Said(p));
        });

        await Case("a folder inside the repository", async () =>
        {
            var outer = new Project(store, root, "inside"); outer.Write("web/a.txt", "a\nend\n"); outer.Write("web/b.txt", "b\nend\n"); outer.Commit("start"); outer.Write("web/a.txt", "a\nmine\n");
            var p = new Project(store, outer.Root, "web", git: false); p.Session.CommitAfterRun = true;
            await Do(p, "Move it", Shell("move a.txt moved.txt"), Add("more", "b"));
            check(Said(p) == "Committed 1 file. a.txt and moved.txt stay out: they had other uncommitted changes." && Held(outer) == "M web/b.txt", "a project that is a folder inside the repository: " + Said(p) + " " + Held(outer));
        });

        await Case("switched on while it works", async () =>
        {
            var p = On("switched"); p.Session.CommitAfterRun = false; p.Write("a.txt", "a\nmine\n");
            await Do(p, "Move it", Shell("move a.txt moved.txt"), () => { p.Session.CommitAfterRun = true; }, Add("more", "b"));
            check(Said(p) == "Committed 1 file. a.txt and moved.txt stay out: they had other uncommitted changes.", "the switch turned on while the run works: " + Said(p));
        });
    }
}

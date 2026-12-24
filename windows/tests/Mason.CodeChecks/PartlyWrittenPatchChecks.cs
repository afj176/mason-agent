using Mason;
using Mason.Code;
using static UndoCommitChecks;

/// <summary>docs/design/review-fixes.md §24 on Windows: apply_patch when one of its files can't be written. The model hears which ones
/// were written before it and why this one wasn't, only those count as changed, and a file that moves is never nowhere.</summary>
static class PartlyWrittenPatchChecks
{
    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "partly-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "sessions"), Path.Combine(root, "profile"));
        async Task<string> Patch(Project p, params string[] lines)
        {
            await new CodeEngine(store, new ScriptedRun.Script(ScriptedRun.Patch(lines)), (_, _) => Task.FromResult(true), () => { }).Run(p.Session, "Apply the patch", default);
            var step = p.Session.Activities.Last(a => a.Tool == "apply_patch"); return step.State + ": " + step.Result;
        }
        static string Show(string text) => text.ReplaceLineEndings(" ⏎ ");
        static string Changed(Project p) => string.Join(", ", p.Session.Changes.Where(c => !c.Restored).Select(c => c.Path));
        Project New(string name, params (string Path, string Text)[] files) { var p = new Project(store, root, name); foreach (var (path, text) in files) p.Write(path, text); p.Commit("start"); return p; }
        async Task Case(string name, Func<Task> body)
        {
            try { await body(); }
            catch (Exception e) { check(false, name + ": " + e.GetType().Name + " " + Show(e.Message)); }
        }

        await Case("read-only", async () =>
        {
            var p = New("read-only", ("a.txt", "one\n"), ("b.txt", "bee\n")); File.SetAttributes(p.At("b.txt"), FileAttributes.ReadOnly);
            var told = await Patch(p, "*** Update File: a.txt", "-one", "+ONE", "*** Update File: b.txt", "-bee", "+BEE", "*** Add File: c.txt", "+c");
            check(told == "Failed: b.txt could not be written: it is marked read-only.\nNot changed: b.txt, c.txt.\nChanged before that:\nEdited a.txt (+1 −1).\n1\tONE", "the model hears which files were written, which weren't and why: " + Show(told));
            check(p.Read("a.txt") == "ONE\n" && p.Read("b.txt") == "bee\n" && !File.Exists(p.At("c.txt")), "the files before it are written, it and the ones after it are not");
            check(Changed(p) == "a.txt" && p.Session.State == "Completed" && p.Session.Detail.Contains("1 file changed", StringComparison.Ordinal), "only what was written counts as changed: " + Changed(p) + " · " + p.Session.Detail);
            CodeRewind.Undo(store, p.Session, p.Session.Turns.Last(t => t.Role == "user").Id);
            check(p.Read("a.txt") == "one\n" && p.Read("b.txt") == "bee\n", "and Undo takes that back");
            told = await Patch(p, "*** Update File: b.txt", "-bee", "+BEE", "*** Update File: a.txt", "-one", "+ONE");
            check(told == "Failed: b.txt could not be written: it is marked read-only.\nNothing was changed." && p.Read("a.txt") == "one\n" && Changed(p) == "", "when it is the first one, nothing was changed: " + Show(told));
            told = await Patch(p, "*** Update File: a.txt", "-one", "+ONE", "*** Delete File: b.txt");
            check(told.StartsWith("Failed: b.txt could not be deleted: it is marked read-only.\nNot changed: b.txt.\nChanged before that:\nEdited a.txt", StringComparison.Ordinal) && p.Read("b.txt") == "bee\n" && Changed(p) == "a.txt", "a file that can't be deleted is not said to be gone: " + Show(told));
            File.SetAttributes(p.At("b.txt"), FileAttributes.Normal);
        });

        await Case("a file that moves", async () =>
        {
            var p = New("moves", ("move.txt", "kept\n"), ("other.txt", "one\n")); Directory.CreateDirectory(p.At("taken.txt"));
            string[] move = ["*** Update File: move.txt", "*** Move to: taken.txt", "-kept", "+KEPT"];
            var told = await Patch(p, move);
            check(p.Read("move.txt") == "kept\n" && Changed(p) == "" && told == "Failed: taken.txt could not be written: a folder has its name.\nNothing was changed.", "one that can't be written at its new place stays at the old one: " + Show(told));
            move[1] = "*** Move to: new.txt";
            using (File.Open(p.At("move.txt"), FileMode.Open, FileAccess.Read, FileShare.Read)) told = await Patch(p, move);
            check(p.Read("move.txt") == "kept\n" && p.Read("new.txt") == "KEPT\n" && Changed(p) == "new.txt" && told == "Failed: move.txt could not be deleted: another program has it open.\nNot changed: move.txt.\nChanged before that:\nCreated new.txt (+1 −0).\n1\tKEPT",
                "one that another program has open is there twice, and the model hears it: " + Show(told));
        });

        await Case("a folder in the place of a file", async () =>
        {
            var p = New("folder", ("old", "file\n"), ("a.txt", "one\n"));
            var told = await Patch(p, "*** Add File: old/in.txt", "+x", "*** Update File: a.txt", "-one", "+ONE", "*** Delete File: old");
            check(told.StartsWith("Completed: Deleted old\nCreated old/in.txt", StringComparison.Ordinal) && Directory.Exists(p.At("old")) && p.Read("old/in.txt") == "x\n" && p.Read("a.txt") == "ONE\n", "a folder can take the place of a file the patch deletes: " + Show(told));
        });
    }
}

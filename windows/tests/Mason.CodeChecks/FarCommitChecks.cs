using System.Reflection;
using System.Text;
using System.Text.Json;
using Mason;
using Mason.Code;
using static UndoCommitChecks;

/// <summary>docs/design/review-fixes.md §3 on Windows: a run that moves the project to a commit where hundreds of files differ. Git
/// says what they hold, so they are not read one by one, and Undo still puts every byte back.</summary>
static class FarCommitChecks
{
    static CodeAction Git(params string[] args) => new("", "run_command", JsonSerializer.SerializeToElement(new { executable = "git", arguments = args, directory = "." }));
    static string Name(int i) => "src/d" + i / 50 + "/f" + i + ".txt";
    static string Different(SortedDictionary<string, string> wanted, SortedDictionary<string, string> found)
    {
        var names = wanted.Keys.Union(found.Keys).Where(k => wanted.GetValueOrDefault(k) != found.GetValueOrDefault(k)).ToArray();
        return names.Length + " files" + (names.Length == 0 ? "" : ": " + string.Join(", ", names.Take(5)));
    }
    static string Undo(Project p) { try { var r = CodeRewind.Undo(p.Store, p.Session, CodeRewind.LatestUndoable(p.Session)!.Id); return $"{r.Restored} back, {r.Created} again, {r.Deleted} removed"; } catch (Exception e) { return e.Message.ReplaceLineEndings(" "); } }

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "far-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "sessions"), Path.Combine(root, "profile"));
        async Task Case(string name, Func<Task> body)
        {
            try { await body(); }
            catch (Exception e) { check(false, name + ": " + e.GetType().Name + " " + e.Message.ReplaceLineEndings(" ")); }
        }
        // Two branches where this many files differ, and two more, in a project where Git writes text with CRLF.
        Project Branches(string name, bool crlf = true, int count = 260)
        {
            var p = new Project(store, root, name); p.Run("config", "core.autocrlf", crlf ? "true" : "false");
            p.Write("same.txt", "the same\n"); p.Write("away.txt", "main\n"); p.Write("letters.txt", "main\n");
            for (int i = 0; i < count; i++) p.Write(Name(i), "main " + i + "\nand more\n");
            p.Commit("start"); p.Run("checkout", "-q", "-b", "other");
            for (int i = 0; i < count; i++) p.Write(Name(i), "other " + i + "\nand more\n");
            p.Write("away.txt", "other\n"); p.Write("letters.txt", "other\n"); p.Commit("other"); p.Run("checkout", "-q", "main");
            return p;
        }

        foreach (var (name, count) in new[] { ("another branch", 260), ("a branch that is near", 9) })
            await Case(name, async () =>
            {
                var p = Branches("branch-" + count, count: count);
                // One file was never checked out, one is the user's own work, one is new.
                p.Run("config", "core.sparseCheckout", "true"); Directory.CreateDirectory(p.At(".git/info")); p.Write(".git/info/sparse-checkout", "/*\n!/away.txt\n"); p.Run("read-tree", "-mu", "HEAD");
                p.Write("same.txt", "my own work\r\n"); p.Write("mine.txt", "mine\n");
                var before = p.Files(); FileStream? held = null;
                // Another program holds one of the files while the run ends. Git needs no look into it: its list is younger.
                await p.Do("Switch", () =>
                {
                    Thread.Sleep(1200); p.Run("update-index", "--force-write-index");
                    held = new FileStream(p.At(Name(7)), FileMode.Open, FileAccess.Read, FileShare.None);
                }, Git("checkout", "-q", "other"));
                held!.Dispose(); var after = p.Files();
                check(!before.ContainsKey("away.txt") && after[Name(7)] == "other 7\r\nand more\r\n" && after["letters.txt"] == "other\r\n" && p.Session.Ending?.Kept == count + 1, name + ": the run is listed whole: " + p.Session.Ending?.Kept);
                var undone = Undo(p);
                check(p.Read(Name(7)) == "main 7\r\nand more\r\n", name + ": a file that another program held open for a moment goes back too: " + p.Read(Name(7)).ReplaceLineEndings("|"));
                check(Different(before, p.Files()) == "0 files", name + ": Undo puts every byte back, and your own work and what was never checked out stay as they are: " + undone + " · " + Different(before, p.Files()));
                CodeRewind.Redo(p.Store, p.Session, p.Request.Id);
                check(Different(after, p.Files()) == "0 files", name + ": Redo brings the run's files again: " + Different(after, p.Files()));
            });

        await Case("many new files", async () =>
        {
            // The files a tool writes often have LF only, whatever Git would check out.
            var p = new Project(store, root, "new-files"); p.Run("config", "core.autocrlf", "true"); p.Write("readme.txt", "start\n"); p.Commit("start");
            p.Run("checkout", "-q", "-b", "kit"); for (int i = 0; i < 260; i++) p.Write(Name(i), "kit " + i + "\nand more\n");
            p.Commit("kit"); p.Run("checkout", "-q", "main"); var before = p.Files();
            await p.Do("Add the kit", null, Git("-c", "core.autocrlf=false", "checkout", "kit", "--", "src"), Git("commit", "-q", "-m", "Add the kit"));
            var after = p.Files(); check(after[Name(3)] == "kit 3\nand more\n" && p.Run("status", "--porcelain") == "", "many new files: they have LF, and Git finds nothing to do: " + after[Name(3)].Replace("\r", "␍").Replace("\n", "␊"));
            var undone = Undo(p);
            check(Different(before, p.Files()) == "0 files", "many new files: Undo removes them again: " + undone + " · " + Different(before, p.Files()));
            CodeRewind.Redo(p.Store, p.Session, p.Request.Id);
            check(Different(after, p.Files()) == "0 files", "many new files: Redo brings them back as they were written: " + Different(after, p.Files()));
        });

        await Case("line endings", async () =>
        {
            // All files have LF on the disk, before and after.
            var p = Branches("endings"); foreach (var branch in new[] { "other", "main" }) p.Run("-c", "core.autocrlf=false", "checkout", "-q", "-f", branch);
            check(p.Read(Name(3)) == "main 3\nand more\n" && p.Run("status", "--porcelain") == "", "line endings: the files have LF, and Git finds nothing to do: " + p.Run("status", "--porcelain"));
            var before = p.Files();
            await p.Do("Take the other texts", null, Git("-c", "core.autocrlf=false", "checkout", "other", "--", "src", "letters.txt"), Git("commit", "-q", "-m", "Other texts"));
            var after = p.Files(); var undone = Undo(p);
            check(Different(before, p.Files()) == "0 files", "line endings: Undo keeps the ones your files had: " + undone + " · " + Different(before, p.Files()));
            CodeRewind.Redo(p.Store, p.Session, p.Request.Id);
            check(Different(after, p.Files()) == "0 files", "line endings: Redo too: " + Different(after, p.Files()));
        });

        await Case("a file the user changes later", async () =>
        {
            var p = Branches("later"); var before = p.Files();
            await p.Do("Switch", null, Git("checkout", "-q", "other"));
            p.Write(Name(9), "other 9\r\nand more\r\nand mine\r\n"); var undone = Undo(p);
            before[Name(9)] = "other 9\r\nand more\r\nand mine\r\n";
            check(Different(before, p.Files()) == "0 files" && undone.Length > 0, "what you change in one of them afterwards stays, and the others go back: " + undone + " · " + Different(before, p.Files()));
        });

        await Case("stopped", () =>
        {
            var p = Branches("stopped", crlf: false); var before = CodeSnapshots.Capture(store.SettingsRoot, p.Root); p.Run("checkout", "-q", "other"); var after = CodeSnapshots.Capture(store.SettingsRoot, p.Root);
            var compare = typeof(CodeSnapshots).GetMethod("Compare")!; string ended = "went on";
            object?[] With(CancellationToken ct) => compare.GetParameters().Select(q => q.Name switch { "a" => before, "b" => after, "fresh" => true, "ct" => ct, "workspace" => p.Root, _ => (object?)store.SettingsRoot }).ToArray();
            try { compare.Invoke(null, With(new CancellationToken(true))); } catch (TargetInvocationException e) when (e.InnerException is OperationCanceledException) { ended = "stopped"; }
            var found = (SnapshotChange[])compare.Invoke(null, With(default))!;
            check(ended == "stopped" && found.Length == 262, "Stop ends the comparison, and it can be made later: " + ended + ", " + found.Length + " files");
            return Task.CompletedTask;
        });
    }
}

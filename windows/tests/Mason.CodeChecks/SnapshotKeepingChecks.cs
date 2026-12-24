using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mason;
using Mason.Code;
using static UndoCommitChecks;

/// <summary>docs/design/review-fixes.md §2 on Windows: which undo points a project keeps. A run with many commands pushes none
/// out, the running request's own stays, the store has a limit, and what the ignore rules hide is noted once.</summary>
static class SnapshotKeepingChecks
{
    static CodeAction Tool(string name, object args) => new("", name, JsonSerializer.SerializeToElement(args));
    static CodeAction Shell(string line) => Tool("run_command", new { executable = Path.Combine(Environment.SystemDirectory, "cmd.exe"), arguments = new[] { "/d", "/c", line }, directory = "." });

    /// <summary>A model that gives these steps, each with something else done first.</summary>
    sealed class Steps(params Func<CodeAction>[] steps) : ICodeModel
    {
        int step;
        public Task<CodeAction> Next(IReadOnlyList<CodeMessage> messages, Action<string> onMessage, CancellationToken ct) =>
            Task.FromResult(step < steps.Length ? steps[step++]() : new CodeAction("The files are ready now.", null, default));
    }

    static string Store(Project p) => CodeSnapshots.Folder(p.Store.SettingsRoot, p.Root);
    static string[] Saved(Project p) => Directory.GetFiles(Path.Combine(Store(p), "manifests"), "*.json");
    static string Of(Project p, Guid? id) => Path.Combine(Store(p), "manifests", id!.Value.ToString("N") + ".json");
    static string Content(Project p, string text) { var hash = CodeProtocol.Hash(System.Text.Encoding.UTF8.GetBytes(text)); return Path.Combine(Store(p), "objects", hash[..2], hash + ".gz"); }
    static void Age(Project p, double days, params string[] texts) { foreach (var text in texts) File.SetLastWriteTimeUtc(Content(p, text), DateTime.UtcNow.AddDays(-days)); }
    /// <summary>More undo points, as other requests in this project leave them: copies of one that is there.</summary>
    static void Fill(Project p, int count, DateTime at)
    {
        var from = Saved(p)[0];
        for (int i = 0; i < count; i++) { var to = Path.Combine(Store(p), "manifests", Guid.NewGuid().ToString("N") + ".json"); File.Copy(from, to); File.SetLastWriteTimeUtc(to, at.AddMilliseconds(i)); }
    }
    static async Task Cleaned() { if (typeof(CodeSnapshots).GetProperty("Cleaning", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null) is Task last) await last; }
    static string Undo(Project p) { try { var r = CodeRewind.Undo(p.Store, p.Session, CodeRewind.LatestUndoable(p.Session)!.Id); return $"{r.Restored} back, {r.Created} again, {r.Deleted} removed"; } catch (Exception e) { return e.Message; } }

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "keeping-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "sessions"), Path.Combine(root, "profile"));
        async Task Case(string name, Func<Task> body)
        {
            try { await body(); }
            catch (Exception e) { check(false, name + ": " + e.GetType().Name + " " + e.Message.ReplaceLineEndings(" ")); }
        }

        await Case("commands and undo points", async () =>
        {
            var p = new Project(store, root, "commands"); p.Write("a.txt", "start\n"); p.Commit("start");
            await p.Do("One", null, Shell("echo one> a.txt")); var first = p.Request;
            check(Saved(p).Length == 2, "a request leaves its undo point, and its commands leave none: " + Saved(p).Length);
            // The first request is an hour old, and many others came after it.
            foreach (var id in new[] { first.SnapshotBefore, first.SnapshotAfter }) File.SetLastWriteTimeUtc(Of(p, id), DateTime.UtcNow.AddHours(-1));
            Fill(p, 190, DateTime.UtcNow.AddMinutes(-30));
            await p.Do("Two", null, [.. Enumerable.Range(0, 12).Select(i => Shell("echo " + i + "> n" + i + ".txt"))]);
            check(Undo(p) == "0 back, 0 again, 12 removed" && Undo(p) == "1 back, 0 again, 0 removed" && p.Read("a.txt") == "start\n", "a run with many commands leaves the undo points of earlier requests: " + p.Session.Detail);
        });

        await Case("the running request", async () =>
        {
            var p = new Project(store, root, "running"); p.Write("a.txt", "start\n"); p.Commit("start");
            // Other sessions work in the same project meanwhile.
            void Others() { Fill(p, 230, DateTime.UtcNow.AddMinutes(1)); CodeSnapshots.Capture(store.SettingsRoot, p.Root); }
            await new CodeEngine(store, new Steps(() => Shell("echo one> a.txt"), () => { Others(); return Shell("echo two> b.txt"); }), (_, _) => Task.FromResult(true), () => { }).Run(p.Session, "Long one", default);
            await Cleaned();
            check(p.Session.State == "Completed" && File.Exists(Of(p, p.Request.SnapshotBefore)) && Saved(p).Length < 210, "the undo point of the running request stays, whatever else is taken meanwhile: " + p.Session.State + " " + Saved(p).Length);
            foreach (var other in Saved(p).Where(f => f != Of(p, p.Request.SnapshotBefore) && f != Of(p, p.Request.SnapshotAfter))) File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddMinutes(-5));
            Fill(p, 150, DateTime.UtcNow.AddMinutes(1)); CodeSnapshots.Capture(store.SettingsRoot, p.Root);
            check(Undo(p) == "1 back, 0 again, 1 removed" && p.Read("a.txt") == "start\n", "and it is as old as the request's end: " + p.Session.Detail);
        });

        await Case("the limit", async () =>
        {
            var p = new Project(store, root, "limit"); p.Write("a.txt", "start\n"); p.Commit("start");
            Guid Take(string text, int minutesAgo) { p.Write("a.txt", text); var id = CodeSnapshots.Capture(store.SettingsRoot, p.Root).Id; File.SetLastWriteTimeUtc(Of(p, id), DateTime.UtcNow.AddMinutes(-minutesAgo)); return id; }
            var oldest = Take("oldest\n", 90); var young = Take("young\n", 80); var kept = Take("kept\n", 1);
            var source = Of(p, kept); for (int i = 0; i < 240; i++) { var to = Path.Combine(Store(p), "manifests", Guid.NewGuid().ToString("N") + ".json"); File.Copy(source, to); File.SetLastWriteTimeUtc(to, DateTime.UtcNow.AddMinutes(-60).AddMilliseconds(i)); }
            Age(p, 3, "oldest\n", "kept\n", "start\n");
            p.Write("a.txt", "newest\n"); CodeSnapshots.Capture(store.SettingsRoot, p.Root); await Cleaned();
            check(Saved(p).Length == 200 && !File.Exists(Of(p, oldest)) && !File.Exists(Of(p, young)) && File.Exists(Of(p, kept)), "the newest undo points are kept, whatever their age: " + Saved(p).Length);
            check(!File.Exists(Content(p, "oldest\n")) && File.Exists(Content(p, "kept\n")) && File.Exists(Content(p, "start\n")) && File.Exists(Content(p, "newest\n")), "content no undo point refers to goes with them, and other content stays");
            check(File.Exists(Content(p, "young\n")), "content of today stays: a run that isn't finished may need it");
        });

        await Case("once a day", async () =>
        {
            var p = new Project(store, root, "daily"); p.Write("a.txt", "start\n"); p.Commit("start");
            // The first command's version of the file is in no undo point.
            await p.Do("Twice", null, Shell("echo between> a.txt"), Shell("echo after> a.txt")); await Cleaned();
            string between = "between\r\n", after = "after\r\n";
            check(File.Exists(Content(p, between)) && File.Exists(Content(p, after)), "what commands made of a file is there while it may be needed");
            Age(p, 2, between, after, "start\n"); CodeSnapshots.Capture(store.SettingsRoot, p.Root); await Cleaned();
            bool waited = File.Exists(Content(p, between));
            if (File.Exists(Path.Combine(Store(p), "cleaned"))) File.SetLastWriteTimeUtc(Path.Combine(Store(p), "cleaned"), DateTime.UtcNow.AddDays(-2));
            CodeSnapshots.Capture(store.SettingsRoot, p.Root); await Cleaned();
            check(waited && !File.Exists(Content(p, between)) && File.Exists(Content(p, after)) && Undo(p) == "1 back, 0 again, 0 removed", "once a day what nothing refers to goes, and the undo point stays whole: " + waited + " " + p.Session.Detail);
            // Content that is needed again after a long time counts as new.
            await p.Do("Again", null, Shell("echo after> a.txt")); Age(p, 2, after); p.Write("a.txt", "start\n"); CodeSnapshots.Capture(store.SettingsRoot, p.Root); p.Write("a.txt", after); CodeSnapshots.Capture(store.SettingsRoot, p.Root);
            check(File.GetLastWriteTimeUtc(Content(p, after)) > DateTime.UtcNow.AddHours(-1), "content that is needed again counts as new");
        });

        await Case("ignored names", async () =>
        {
            foreach (var git in new[] { true, false })
            {
                string where = git ? "in a Git project: " : "in a plain folder: ";
                var p = new Project(store, root, git ? "ignored" : "ignored-plain", git); p.Write("a.txt", "start\n"); p.Write(".gitignore", "*.o\n");
                for (int i = 0; i < 300; i++) p.Write("build output/object number " + i + ".o", "o" + i); if (git) p.Commit("start");
                // The run stops ignoring them, so its end sees 300 files its beginning noted as left out.
                await p.Do("Stop ignoring", null, Shell("echo *.tmp> .gitignore"), Shell("echo made> made.txt"));
                var before = Of(p, p.Request.SnapshotBefore);
                check(new FileInfo(before).Length < 4000 + (git ? 0 : 1000), where + "a long list of ignored names is not in every undo point: " + new FileInfo(before).Length);
                check(CodeSnapshots.Read(store.SettingsRoot, p.Root, p.Request.SnapshotBefore!.Value)?.LeftOut?.Length == 300, where + "and it is read back whole");
                check(Undo(p) == "1 back, 0 again, 1 removed" && Directory.GetFiles(p.At("build output")).Length == 300 && !File.Exists(p.At("made.txt")), where + "Undo leaves the files that were ignored when the run began: " + p.Session.Detail);
                CodeRewind.Redo(store, p.Session, p.Request.Id);
                // An undo point of an earlier version has the list inside; one whose list is lost is like one that noted nothing.
                var saved = JsonNode.Parse(File.ReadAllText(before))!.AsObject(); saved.Remove("LeftOutIn"); saved["LeftOut"] = new JsonArray([.. Enumerable.Range(0, 300).Select(i => (JsonNode)("build output/object number " + i + ".o"))]);
                File.WriteAllText(before, saved.ToJsonString());
                check(Undo(p) == "1 back, 0 again, 1 removed" && Directory.GetFiles(p.At("build output")).Length == 300, where + "the same with one an earlier version saved: " + p.Session.Detail);
                CodeRewind.Redo(store, p.Session, p.Request.Id); saved.Remove("LeftOut"); saved["LeftOutIn"] = new string('a', 64); File.WriteAllText(before, saved.ToJsonString());
                check(Undo(p) == "1 back, 0 again, 1 removed" && Directory.GetFiles(p.At("build output")).Length == 300, where + "and with one whose list is lost: " + p.Session.Detail);
            }
        });

        await Case("a project check", async () =>
        {
            var p = new Project(store, root, "checked"); p.Write("a.txt", "start\n");
            p.Write("mason.workflows.json", JsonSerializer.Serialize(new { version = 1, workflows = new { tests = new { executable = "cmd.exe", arguments = new[] { "/d", "/c", "echo checked" }, beforeVerify = true } } }));
            p.Commit("start"); CodeTrust.Trust(store.SettingsRoot, p.Root);
            await p.Do("Change it", null, Shell("echo one> a.txt"));
            check(p.Session.Verification == "Project verification passed" && p.Request.VerifiedSnapshot is { } id && CodeSnapshots.Read(store.SettingsRoot, p.Root, id) is { Files.Length: 1 } && Saved(p).Length == 3,
                "the state a project check passed on is kept with the request's undo point: " + p.Session.Verification + " " + Saved(p).Length);
        });

        await Case("a message without an undo point", async () =>
        {
            var p = new Project(store, root, "without"); p.Write("a.txt", "start\n"); p.Commit("start");
            await p.Do("One", null, Shell("echo one> a.txt")); File.Delete(Of(p, p.Request.SnapshotBefore));
            string said = ""; try { CodeTurnRewind.Apply(store, p.Session, p.Request.Id, RewindScope.Both); } catch (InvalidOperationException e) { said = e.Message; }
            check(said == "The files can't be put back: Mason kept no undo point for this message." && !CodeTurnRewind.Plan(store, p.Session, p.Request.Id).CanFiles && p.Read("a.txt") == "one\r\n" && p.Session.Turns.Count > 0,
                "a rewind to a message whose undo point is gone says so, and nothing moves: " + said);
        });
    }
}

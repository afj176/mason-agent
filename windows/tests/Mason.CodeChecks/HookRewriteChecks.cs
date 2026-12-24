using System.Text;
using Mason;
using Mason.Code;
using static ScriptedRun;
using static UndoCommitChecks;

/// <summary>docs/design/review-fixes.md §2 on Windows: what a hook makes of a file Mason just edited, as a formatter does, belongs to
/// the request like the edit itself, and so does what a command makes of it. Undo, Undo file, its parts, the lines shown and the
/// commit after the run all go by it.</summary>
static class HookRewriteChecks
{
    const string Start = "first\nlast\n", Edited = "first by Mason\nlast\n", Formatted = Edited + "formatted\n", Format = "type format.txt >> a.txt";
    static string Hook(string moment, string matcher, string command) =>
        """{"hooks":{"MOMENT":[{"matcher":"MATCHER","hooks":[{"type":"command","command":"COMMAND"}]}]}}""".Replace("MOMENT", moment).Replace("MATCHER", matcher).Replace("COMMAND", command);

    public static async Task Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "hook-rewrite-" + Guid.NewGuid().ToString("N")[..8]); Directory.CreateDirectory(root);
        using var store = new CodeStore(Path.Combine(root, "sessions"), Path.Combine(root, "profile"));
        async Task Case(string name, Func<Task> body)
        {
            try { await body(); }
            catch (Exception e) { check(false, name + ": " + e.GetType().Name + " " + e.Message.ReplaceLineEndings(" ")); }
        }
        Project Fresh(string name, string? hooks, bool git = true)
        {
            var p = new Project(store, root, name.Replace(' ', '-'), git);
            p.Write("a.txt", Start); p.Write("format.txt", "formatted\n");
            if (hooks != null) p.Write(".mason/hooks.json", hooks);
            if (git) p.Commit("start");
            CodeTrust.Trust(store.SettingsRoot, p.Root);
            return p;
        }
        CodeAction[] edit = [See("a.txt"), Edit("a.txt", "first", "first by Mason")];

        foreach (var (name, hooks, git, more) in new (string, string?, bool, CodeAction[])[]
        {
            ("a hook after the edit", Hook("PostToolUse", "Edit|Write", Format), true, []),
            ("a hook before the answer", Hook("Stop", "", Format), false, []),
            ("a workflow after an edit", null, true, []),
            ("a command after the edit", null, false, [Shell(Format)])
        }) await Case(name, async () =>
        {
            var p = Fresh(name, hooks, git);
            if (name.StartsWith("a workflow"))
            {
                p.Write("mason.workflows.json", """{"version":1,"workflows":{"format":{"executable":"cmd.exe","arguments":["/d","/c","type format.txt >> a.txt"],"events":["afterEdit"]}}}"""); p.Commit("workflow");
                CodeProjectPolicy.Command("hooks on", store.SettingsRoot, p.Root); p.Session.Permission = CodePermission.Auto;
            }
            await Do(p, "Change it", [.. edit, .. more]);
            check(p.Read("a.txt") == Formatted && Rows(p.Session) == "a.txt" && p.Session.Changes.Single().After == Formatted, name + ": the list shows the file as it was left: " + Line(p.Session.Changes.Single().After));
            CodeRewind.Undo(store, p.Session, p.Request.Id);
            check(p.Read("a.txt") == Start && Rows(p.Session) == "a.txt undone", name + ": Undo takes it back with the edit: " + Line(p.Read("a.txt")));
            CodeRewind.Redo(store, p.Session, p.Request.Id);
            check(p.Read("a.txt") == Formatted && Rows(p.Session) == "a.txt", name + ": Redo brings both again: " + Line(p.Read("a.txt")));
            string said = UndoFile(p, "a.txt");
            check(said == "Put a.txt back as it was." && p.Read("a.txt") == Start, name + ": Undo file takes back both: " + said);
        });

        await Case("a part", async () =>
        {
            var p = Fresh("a part", Hook("PostToolUse", "Edit|Write", Format));
            await Do(p, "Change it", [.. edit]);
            check(CodeChangeDecisions.Hunks(p.Session.Changes.Single()).Count == 2, "the hook's line is a part of the change");
            string said = UndoFile(p, "a.txt", 1);
            check(p.Read("a.txt") == Edited, "and can be undone by itself: " + said + " · " + Line(p.Read("a.txt")));
            said = UndoFile(p, "a.txt");
            check(p.Read("a.txt") == Start, "and the rest after it: " + said);
        });

        await Case("the commit after the run", async () =>
        {
            var p = Fresh("commit", Hook("PostToolUse", "Edit|Write", Format)); p.Session.CommitAfterRun = true;
            await Do(p, "Change it", [.. edit, (Action)(() => p.Write("a.txt", "mine\n"))]);
            string held = p.Run("show", "HEAD:a.txt") + "\n";
            check(held == Formatted && p.Read("a.txt") == "mine\n", "the commit holds what the hook made of the edit, also when the user saved the file since: " + Line(held) + " · " + p.Committed?.Result);
        });

        await Case("before the next request", async () =>
        {
            var p = Fresh("next request", null);
            await Do(p, "Request one", [.. edit]);
            p.Write(".mason/hooks.json", Hook("UserPromptSubmit", "", Format));
            await Do(p, "Request two", Make("b.txt", "bee\n"));
            CodeRewind.Undo(store, p.Session, p.Request.Id);
            check(p.Read("a.txt") == Edited && p.Read("b.txt") == "<none>", "a hook that runs as a request begins is that request's work: " + Line(p.Read("a.txt")));
            CodeRewind.Redo(store, p.Session, p.Request.Id);
            string said = UndoFile(p, "a.txt");
            check(p.Read("a.txt") == Start, "and Undo file takes it back with the edit before it: " + said);
        });

        await Case("a run that was cut off", async () =>
        {
            // Mason ended in the middle of it, so it has only its notes about its own edits.
            var p = Fresh("cut off", Hook("PostToolUse", "Edit|Write", Format));
            await Do(p, "Request one", [.. edit]); p.Request.SnapshotAfter = null;
            await Do(p, "Request two", Make("b.txt", "bee\n"));
            var done = CodeTurnRewind.Apply(store, p.Session, p.Session.Turns.First(t => t.Role == "user").Id, RewindScope.Files);
            check(p.Read("a.txt") == Start && done.Files!.Conflicts.Length == 0, "a run that was cut off: the file goes back with what the hook made of it: " + done.Summary);
        });

        await Case("JSON", async () =>
        {
            foreach (var (name, content, command, wanted) in new[] { ("mends", "{\\\"a\\\": 1", "echo }>> x.json", false), ("breaks", "{\\\"a\\\": 1}", "echo }>> x.json", true) })
            {
                var p = Fresh("json " + name, Hook("PostToolUse", "Write", command));
                await Do(p, "Write it", Make("x.json", content.Replace("\\", "") + "\n"));
                check((p.Session.Verification == "Invalid JSON after editing: x.json") == wanted, "JSON that a hook " + name + " is judged as the hook left it: " + p.Session.Verification);
            }
        });

        await Case("a byte order mark", async () =>
        {
            var p = Fresh("mark", Hook("PostToolUse", "Edit|Write", "copy /b mark.bin+a.txt t.tmp >nul & move /y t.tmp a.txt >nul"));
            File.WriteAllBytes(p.At("mark.bin"), Encoding.UTF8.GetPreamble());
            await Do(p, "Change it", [.. edit]);
            bool marked = File.ReadAllBytes(p.At("a.txt")) is [0xEF, 0xBB, 0xBF, ..]; string said = UndoFile(p, "a.txt");
            check(marked && File.ReadAllBytes(p.At("a.txt")).SequenceEqual(Encoding.UTF8.GetBytes(Start)), "Undo file also takes back a byte order mark that a hook wrote: " + said);
        });

        await Case("no text any more", async () =>
        {
            var p = Fresh("no text", null); File.WriteAllBytes(p.At("zero.bin"), [0, 1, 2]);
            await Do(p, "Change it", [.. edit, Shell("copy /b zero.bin a.txt >nul")]);
            string part = UndoFile(p, "a.txt", 0); bool stayed = File.ReadAllBytes(p.At("a.txt")).SequenceEqual(new byte[] { 0, 1, 2 }); string said = UndoFile(p, "a.txt");
            check(stayed && part.Contains("left as it is") && p.Read("a.txt") == Start, "a file a command made something else of has no parts to undo, and comes back whole: " + part + " · " + said);
        });

        await Case("made and removed", async () =>
        {
            var p = Fresh("made and removed", null);
            await Do(p, "Try it", Make("t.txt", "a try\n"), Shell("del t.txt"), Make("kept.txt", "kept\n"));
            check(Rows(p.Session) == "kept.txt" && p.Request.Edits.Select(e => e.Path).SequenceEqual(["kept.txt"]), "a file the run made and a command of it removed is no change: " + Rows(p.Session));
        });

        await Case("kept before", async () =>
        {
            var p = Fresh("kept before", null);
            await Do(p, "Request one", [.. edit]); CodeChangeDecisions.KeepAll(store, p.Session);
            await Do(p, "Request two", Shell(Format));
            check(Rows(p.Session) == "a.txt" && p.Session.Changes.Single().After == Formatted, "a kept file a command changes again is open again: " + Rows(p.Session));
        });

        await Case("the user's version", async () =>
        {
            // The user saved it before the hook went over it: what the hook made of it begins there.
            var p = Fresh("the user's", Hook("PostToolUse", "Write", Format));
            await Do(p, "Change it", [.. edit, (Action)(() => p.Write("a.txt", "mine\n")), Make("b.txt", "bee\n")]);
            string rows = Rows(p.Session), after = p.Read("a.txt"), said = UndoFile(p, "a.txt");
            check(rows == "b.txt, a.txt" && after == "mine\nformatted\n" && p.Read("a.txt") == "mine\n" && p.Session.Changes[0].After == Edited, "a version of the user's stays theirs, also when a hook goes over it: " + rows + " · " + said + " " + Line(p.Read("a.txt")));
        });
    }
}

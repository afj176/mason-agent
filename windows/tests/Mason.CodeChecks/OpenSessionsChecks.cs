using Mason.Code;

/// <summary>A session is open in one program at a time (docs/design/review-fixes.md §14): a second mason in a project
/// starts a session of its own, and --resume takes the newest one that is free or says which one is not.
/// Fast run: Mason.CodeChecks --open-sessions-checks FOLDER.</summary>
static class OpenSessionsChecks
{
    public static void Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "open sessions");
        var host = Directory.CreateDirectory(Path.Combine(root, "home")).FullName;
        var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        static CodeSession Used(CodeStore store, string workspace, string title)
        {
            var session = store.New(workspace); session.Title = title; session.Turns.Add(new CodeTurn { Role = "user", Text = title });
            store.Save(session); return session;
        }
        string Refused(string wanted)
        {
            try { using var opened = CodeTerminalStores.Resume(host, project, wanted).Store; return "opened"; }
            catch (ArgumentException error) { return error.Message; }
        }
        const string nothing = "No saved session to resume in this folder.", elsewhere = "That session is open in another mason. Close it there, or start a new one with mason.";
        check(Refused("") == nothing, "A folder without sessions has none to resume");

        CodeSession one, two;
        using (var first = CodeTerminalStores.Open(host, project))
        {
            one = Used(first, project, "The first terminal");
            check(Refused("") == elsewhere, "The only session is open in another mason, and --resume says so");
            using (var second = CodeTerminalStores.Open(host, project))
            {
                check(second.Root != first.Root && second.Summaries.Count == 0, "A second mason in the folder doesn't share the first one's sessions");
                two = Used(second, project, "The second terminal");
            }
            Thread.Sleep(20); one.Turns.Add(new CodeTurn { Role = "assistant", Text = "Done." }); first.Save(one); first.Save(Used(first, project, "Another one"));
            var free = CodeTerminalStores.Resume(host, project, "");
            using (free.Store) check(free.Session.Id == two.Id && free.Note is "2 newer sessions are open in another mason. This is the newest one that is free." or "“Another one” is open in another mason. This is the newest session that is free.", "--resume takes the newest session that is free and says it skipped newer ones: " + free.Note);
            check(Refused(one.Id.ToString("N")[..8]) == elsewhere && Refused(one.Id.ToString("D")) == elsewhere, "Naming a session that is open in another mason says so");
            var named = CodeTerminalStores.Resume(host, project, two.Id.ToString("N")[..12]);
            using (named.Store) check(named.Session.Id == two.Id && named.Note == null, "A free session is opened by its name");
            check(Refused("00000000") == nothing, "An unknown name is not said to be open elsewhere");
        }
        var alone = CodeTerminalStores.Resume(host, project, "");
        using (alone.Store) check(alone.Session.Title == "Another one" && alone.Note == null, "With no other mason --resume takes the newest one of all");
        var older = CodeTerminalStores.Resume(host, project, two.Id.ToString("N"));
        using (older.Store) check(older.Session.Id == two.Id, "A session that the second terminal made is found when the first one is closed too");
        check(CodeTerminalStores.Skipped(["The cart"]) == "“The cart” is open in another mason. This is the newest session that is free.", "One skipped session is named");

        Listed(Path.Combine(root, "listed"), Used, check);

        var journal = Path.Combine(root, "journal");
        using (CodeTerminalStores.Journal(journal, host, resume: false))
        {
            string Said(bool resume) { try { CodeTerminalStores.Journal(journal, host, resume).Dispose(); return "opened"; } catch (InvalidOperationException error) { return error.Message; } }
            check(Said(true) == elsewhere && Said(false) == "Another mason is using that journal folder. Give another one with --profile.", "exec on a journal that is in use says so in plain words");
        }
    }

    /// <summary>What /resume lists and opens by its number: the sessions of every mason in the project.</summary>
    static void Listed(string root, Func<CodeStore, string, string, CodeSession> used, Action<bool, string> check)
    {
        var host = Directory.CreateDirectory(Path.Combine(root, "home")).FullName; var project = Directory.CreateDirectory(Path.Combine(root, "project")).FullName;
        CodeSession New(CodeStore store, string title) { Thread.Sleep(20); return used(store, project, title); }
        using var first = CodeTerminalStores.Open(host, project); var one = New(first, "In the first");
        using (var second = CodeTerminalStores.Open(host, project))
        {
            New(second, "In the second"); var empty = second.New(project); second.Save(empty); New(second, "In another folder").Workspace = root;
            second.Save(second.Sessions.Single(s => s.Title == "In another folder"));
            var working = New(second, "At work"); working.State = "Running"; second.Save(working);
            string Rows(CodeStore own, Guid current) => string.Join(" | ", CodeTerminalStores.List(own, host, project, current, out _).Select(l => l.Row.Title + ", " + l.Row.State + (l.Open ? ", open" : "")));
            check(Rows(first, one.Id) == "At work, Running, open | In the second, Ready, open | In the first, Ready", "/resume lists what another mason saved, newest first, and says that it is open there: " + Rows(first, one.Id));
            check(Rows(second, empty.Id).Split(" | ").Length == 4 && Rows(second, empty.Id).EndsWith("In the first, Ready, open"), "The other mason lists the first one's, and its own empty session as the current one: " + Rows(second, empty.Id));
            string said = ""; try { CodeTerminalStores.Take(second.Root, host).Dispose(); } catch (ArgumentException e) { said = e.Message; }
            check(said == CodeTerminalStores.Elsewhere, "A session that is open there is not opened a second time: " + said);
        }
        var rows = CodeTerminalStores.List(first, host, project, one.Id, out var unreadable);
        check(rows.Count == 3 && rows.All(r => !r.Open) && unreadable.Count == 0, "None is open elsewhere once the other mason has ended");
        using (var free = CodeTerminalStores.Take(rows.Single(r => r.Row.Title == "In the second").Root, host))
            check(free.Find(rows.Single(r => r.Row.Title == "In the second").Row.Id)?.Turns.Count == 1 && CodeTerminalStores.List(free, host, project, Guid.Empty, out _).Count == 3, "Its session is opened from there, and the list stays the same");
    }
}

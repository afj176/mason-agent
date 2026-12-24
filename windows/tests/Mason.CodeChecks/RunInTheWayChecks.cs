using Mason.Code;

/// <summary>docs/design/review-fixes.md §25: while a run works, other sessions and projects are free, and what has to wait says why.</summary>
static class RunInTheWayChecks
{
    public static void Run(string root, Action<bool, string> check)
    {
        var home = Path.Combine(root, "in-the-way-" + Guid.NewGuid().ToString("N")[..8]);
        string Folder(string name) => Directory.CreateDirectory(Path.Combine(home, name)).FullName;
        using var store = new CodeStore(Path.Combine(home, "data"));
        CodeProject busy = store.AddProject(Folder("busy")), idle = store.AddProject(Folder("idle"));
        CodeSession New(CodeProject project, string title) { var session = store.New(project.Workspace); session.Title = title; store.Save(session); return session; }
        CodeSession working = New(busy, "Works"), beside = New(busy, "Beside"), other = New(idle, "Other");
        working.State = "Running"; store.Save(working);
        static string Refused(Action act) { try { act(); return ""; } catch (InvalidOperationException e) { return e.Message; } }

        var added = store.AddProject(Folder("new")); var started = New(added, "Started");
        check(store.Projects.Contains(added) && store.Find(started.Id) != null, "a project is added and a session starts in it while a run works");
        check(CodeRunInTheWay.Delete(beside.State) == null && Refused(() => store.Delete(beside.Id)) == "" && store.Find(beside.Id) == null, "a session beside the run can be deleted");
        check(CodeRunInTheWay.Delete(working.State) is { Length: > 0 } kept && Refused(() => store.Delete(working.Id)) == kept, "the one that works can't: " + CodeRunInTheWay.Delete(working.State));
        string? Why(CodeProject project) => CodeRunInTheWay.Remove(store.SummariesFor(project.Id).Select(s => s.State));
        check(Why(idle) == null && Refused(() => store.RemoveProject(idle.Id)) == "" && !store.Projects.Contains(idle), "a project without the run can be taken off the list");
        check(Why(busy) is { Length: > 0 } first && Refused(() => store.RemoveProject(busy.Id)) == first && store.Projects.Contains(busy), "the one with the run can't: " + Why(busy));
        check(CodeRunInTheWay.Elsewhere(working.Title) == "A request is running in Works. Wait for it to finish, or stop it there.", "what needs a run of its own names the session that works");

        // A design handed over from the terminal is taken into its session, unless that one works.
        var handed = New(added, "Drawn"); handed.Updated = DateTimeOffset.UtcNow.AddMinutes(1); var file = CodeSessionTransfer.Export(handed, sanitize: false);
        check(CodeDesignHandoff.Import(store, file) == handed, "a design from the terminal opens while a run works in another session");
        handed.State = "Awaiting review"; handed.Turns.Add(new() { Role = "user", Text = "The run's own request" });
        check(Refused(() => CodeDesignHandoff.Import(store, file)).Length > 0 && handed.Turns.Count == 1, "but never over the run of its own session");
    }
}

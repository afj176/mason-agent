using Mason.Code;

/// <summary>The session that was clicked opens although the project list can't be saved, and one line says that it wasn't remembered.</summary>
static class OpenSessionChecks
{
    public static void Run(string root, Action<bool, string> check)
    {
        var home = Path.Combine(root, "open-" + Guid.NewGuid().ToString("N")[..8]); var data = Path.Combine(home, "data"); Guid first, second; string file;
        using (var store = new CodeStore(data))
        {
            var project = store.AddProject(Directory.CreateDirectory(Path.Combine(home, "project")).FullName);
            CodeSession a = store.New(project.Workspace), b = store.New(project.Workspace); store.Save(a); store.Save(b); (first, second) = (a.Id, b.Id);
            check(store.Remember(project.Id, first) == null, "what is open is noted, and nothing is said about it");
            file = Path.Combine(data, "code-projects.json"); File.SetAttributes(file, FileAttributes.ReadOnly);
            var said = store.Remember(project.Id, second);
            check(said?.Contains("code-projects.json", StringComparison.Ordinal) == true, "a list that can't be written is only said: " + said);
            check(store.Remember(project.Id, Guid.NewGuid()) != null, "so is a session that is gone by now");
            File.SetAttributes(file, FileAttributes.Normal);
        }
        using (var store = new CodeStore(data)) check(store.SelectedSession?.Id == first, "Mason then begins with the one it noted last");
        using (var store = new CodeStore(data)) check(store.Remember(store.SelectedProject!.Id, second) == null, "once it can be written, the next one is noted again");
        using (var store = new CodeStore(data)) check(store.SelectedSession?.Id == second, "and opens first");
    }
}

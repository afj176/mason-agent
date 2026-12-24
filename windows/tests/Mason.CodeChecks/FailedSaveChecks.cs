using Mason.Code;

/// <summary>What a save that fails throws is what the window catches: a timer, a click or a queued call must never end Mason
/// over a file it may not write.</summary>
static class FailedSaveChecks
{
    public static void Run(string root, Action<bool, string> check)
    {
        var home = Path.Combine(root, "failed-saves-" + Guid.NewGuid().ToString("N")[..8]); var project = Directory.CreateDirectory(Path.Combine(home, "project")).FullName;
        void Fails(string what, string file, Action save)
        {
            Exception? thrown = null; if (File.Exists(file)) File.SetAttributes(file, FileAttributes.ReadOnly);
            try { save(); } catch (Exception e) { thrown = e; }
            finally { if (File.Exists(file)) File.SetAttributes(file, FileAttributes.Normal); }
            check(thrown != null && CodeSavedFile.Failed(thrown), $"{what} can't be saved: {(thrown == null ? "nothing was thrown" : thrown.GetType().Name)}");
        }
        using var store = new CodeStore(Path.Combine(home, "data")); store.AddProject(project);
        var session = store.New(project); store.Save(session);
        var journal = Directory.GetFiles(Path.Combine(home, "data"), session.Id.ToString("N") + ".json", SearchOption.AllDirectories).Single();
        Fails("a comment in a session whose file is read-only", journal, () => store.Save(session));
        var settings = Path.Combine(home, "data", "appearance.json"); CodeSavedFile.Write(settings, new Dictionary<string, string> { ["Mode"] = "dark" }, "The saved settings");
        Fails("a setting in a read-only file", settings, () => CodeSavedFile.Write(settings, new Dictionary<string, string> { ["Mode"] = "light" }, "The saved settings"));
        File.WriteAllText(settings, "{"); Fails("a setting in a damaged file", settings, () => CodeSavedFile.Write(settings, new Dictionary<string, string>(), "The saved settings"));
        CodeNotes.Dismiss(home, project, "Not this one"); var dismissed = Directory.GetFiles(Path.Combine(home, "project-notes"), "*.json", SearchOption.AllDirectories).Single(f => File.ReadAllText(f).Contains("Not this one", StringComparison.Ordinal));
        Fails("a note that was turned down", dismissed, () => CodeNotes.Dismiss(home, project, "Nor this one"));
        session.Turns.Add(new() { Role = "assistant", Text = new string('x', 25 * 1024 * 1024) });
        Fails("a session past 24 MB", journal + "-", () => store.Save(session));
        session.Turns.Clear(); store.Save(session); check(!CodeSavedFile.Failed(new NullReferenceException()), "a mistake of Mason's own is none of these");
    }
}

using System.Text;
using System.Text.Json;
using Mason.Code;

/// <summary>One damaged session or project file is left out and named, and every other one shows
/// (docs/design/review-fixes.md §25). The file itself is never changed or deleted.
/// Fast run: Mason.CodeChecks --damaged-file-checks FOLDER.</summary>
static class DamagedFileChecks
{
    static readonly byte[] Damaged = Encoding.UTF8.GetBytes("{\"Id\":\"half a ses");
    static string Said(Action action) { try { action(); return ""; } catch (Exception error) { return error.GetType().Name + ": " + error.Message; } }

    sealed class Place
    {
        public string Folder { get; }
        public string Work { get; }
        public string Projects => Path.Combine(Folder, "code-projects.json");
        public string FileOf(CodeSession session) => Path.Combine(Folder, "code-sessions", session.Id.ToString("N") + ".json");
        /// <summary>Three sessions in two projects; the last one was open last.</summary>
        public CodeSession First, Second, Third;
        public Place(string root, string name)
        {
            Folder = Path.Combine(root, name, "home"); Work = Directory.CreateDirectory(Path.Combine(root, name, "shop")).FullName;
            var other = Directory.CreateDirectory(Path.Combine(root, name, "blog")).FullName;
            using var store = new CodeStore(Folder);
            CodeSession Used(string workspace, string title) { var s = store.New(workspace); s.Title = title; s.Turns.Add(new CodeTurn { Role = "user", Text = title }); s.Updated = DateTimeOffset.UtcNow; store.Save(s); Thread.Sleep(15); return s; }
            Second = Used(other, "A post"); First = Used(Work, "The cart"); Third = Used(Work, "The total");
        }
    }

    public static void Run(string root, Action<bool, string> check)
    {
        root = Path.Combine(root, "damaged files");
        const string lead = "1 session could not be read: ";

        // Read in full, as without an index.
        var whole = new Place(root, "whole");
        File.WriteAllBytes(whole.FileOf(whole.First), Damaged); File.Delete(Path.Combine(whole.Folder, CodeStore.IndexFile));
        string said = Said(() =>
        {
            using var store = new CodeStore(whole.Folder);
            check(store.Sessions.Select(s => s.Title).Order().SequenceEqual(["A post", "The total"]) && store.Projects.Count == 2, "A damaged session is left out and every other one shows");
            check(store.Unreadable.SequenceEqual([lead + whole.First.Id.ToString("N") + ".json"]) && store.UnreadableFiles.SequenceEqual([whole.FileOf(whole.First)]), "It is named");
            store.Save(store.Sessions[0]); store.New(whole.Work);
        });
        check(said == "" && File.ReadAllBytes(whole.FileOf(whole.First)).AsSpan().SequenceEqual(Damaged), "And its file stays as it is " + said);

        // From the index, where the damaged one is the session that was open last.
        var last = new Place(root, "last");
        var written = File.GetLastWriteTimeUtc(last.FileOf(last.Third)); var good = File.ReadAllBytes(last.FileOf(last.Third));
        File.WriteAllBytes(last.FileOf(last.Third), Damaged); File.SetLastWriteTimeUtc(last.FileOf(last.Third), written);
        said = Said(() =>
        {
            using var store = new CodeStore(last.Folder, lazy: true);
            check(store.LoadedCount == 0 && store.Unreadable.Count == 0, "Opening from the index reads no session");
            check(store.SelectedSession?.Title == "The cart", "When the session that was open last is damaged, Mason starts with the next one of its project");
            check(store.Unreadable.SequenceEqual([lead + last.Third.Id.ToString("N") + ".json"]) && !store.Summaries.Any(r => r.Id == last.Third.Id), "The damaged one is no longer listed as a session, but named");
            check(store.Find(last.Third.Id) == null && store.New(last.Work).Workspace == last.Work, "A new session in that project starts as ever");
        });
        check(said == "", "Mason starts " + said);
        said = Said(() =>
        {
            using var store = new CodeStore(last.Folder, lazy: true);
            check(!store.AllLoaded && store.LoadedCount <= 1 && store.Unreadable.Count == 1 && store.Summaries.Count == 3, "The next start is as quick as before, and still names it");
        });
        check(said == "" && File.ReadAllBytes(last.FileOf(last.Third)).AsSpan().SequenceEqual(Damaged), "The damaged file is still as it was " + said);
        File.WriteAllBytes(last.FileOf(last.Third), good);
        using (var store = new CodeStore(last.Folder, lazy: true)) check(store.Unreadable.Count == 0 && store.Summaries.Count == 4 && store.Find(last.Third.Id)?.Title == "The total", "Put right again, it is back in the list");

        // A session that was working when Mason closed.
        var running = new Place(root, "running");
        using (var store = new CodeStore(running.Folder)) { var s = store.Find(running.First.Id)!; s.State = "Running"; store.Save(s); s = store.Find(running.Second.Id)!; s.State = "Running"; store.Save(s); }
        written = File.GetLastWriteTimeUtc(running.FileOf(running.First));
        File.WriteAllBytes(running.FileOf(running.First), Damaged); File.SetLastWriteTimeUtc(running.FileOf(running.First), written);
        File.SetAttributes(running.FileOf(running.Second), FileAttributes.ReadOnly);
        said = Said(() =>
        {
            using var store = new CodeStore(running.Folder, lazy: true);
            check(store.Unreadable.SequenceEqual([lead + running.First.Id.ToString("N") + ".json"]) && store.Find(running.Second.Id) is { State: "Interrupted" }, "A session that was working, and is damaged or can't be written, holds up no other");
        });
        check(said == "", "Mason starts with those too " + said);
        File.SetAttributes(running.FileOf(running.Second), FileAttributes.Normal);

        // Several, in every way a file can be wrong.
        var several = new Place(root, "several");
        File.WriteAllBytes(several.FileOf(several.First), []);
        File.WriteAllText(several.FileOf(several.Second), "null");
        File.WriteAllText(Path.Combine(several.Folder, "code-sessions", "notes.json"), File.ReadAllText(several.FileOf(several.Third)).Replace("\"Workspace\": \"", "\"Workspace\": \"?"));
        said = Said(() =>
        {
            using var store = new CodeStore(several.Folder, lazy: true);
            var names = new[] { several.First.Id.ToString("N") + ".json", several.Second.Id.ToString("N") + ".json", "notes.json" }.Order(StringComparer.OrdinalIgnoreCase);
            check(store.Sessions.Single().Title == "The total" && store.Unreadable.SequenceEqual(["3 sessions could not be read: " + string.Join(", ", names)]), "Several are named in one line");
        });
        check(said == "", "Mason starts with several of them " + said);

        // The project list.
        var list = new Place(root, "list");
        File.WriteAllBytes(list.Projects, Damaged);
        said = Said(() =>
        {
            using var store = new CodeStore(list.Folder, lazy: true);
            var aside = Path.Combine(list.Folder, "code-projects.damaged.json");
            check(store.Projects.Select(p => p.Name).Order().SequenceEqual(["blog", "shop"]) && store.SelectedSession?.Title == "The total", "A damaged project list is made again from the sessions");
            check(store.Unreadable.SequenceEqual(["The project list could not be read: code-projects.damaged.json"]) && store.UnreadableFiles.SequenceEqual([aside]) && File.ReadAllBytes(aside).AsSpan().SequenceEqual(Damaged), "The damaged one is kept as it was, under another name, and named");
        });
        check(said == "", "Mason starts with a damaged project list " + said);
        using (var store = new CodeStore(list.Folder, lazy: true)) check(store.Projects.Count == 2 && store.Unreadable.Count == 0, "The next start has a good list again");
        File.WriteAllBytes(list.Projects, "[]"u8.ToArray());
        using (var store = new CodeStore(list.Folder, lazy: true)) check(store.Unreadable.SequenceEqual(["The project list could not be read: code-projects.damaged-2.json"]) && File.ReadAllBytes(Path.Combine(list.Folder, "code-projects.damaged.json")).AsSpan().SequenceEqual(Damaged), "A second damaged list doesn't take the place of the first");
        // Another program has the files open, such as one that makes backups: that is no damage.
        FileStream Open(string file) => new(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        var open = new Place(root, "open"); File.Delete(Path.Combine(open.Folder, CodeStore.IndexFile));
        using (var first = Open(open.Projects)) using (var second = Open(open.FileOf(open.First)))
        using (var store = new CodeStore(open.Folder))
            check(store.Unreadable.Count == 0 && store.Sessions.Count == 3 && store.Projects.Count == 2 && !Directory.EnumerateFiles(open.Folder, "*damaged*").Any(), "Sessions and a project list that another program has open are read all the same: " + string.Join(", ", store.Unreadable));
        using (var index = Open(Path.Combine(open.Folder, CodeStore.IndexFile))) check(CodeStore.ReadIndex(open.Folder)?.Count == 3, "And so is the list of sessions of another terminal");
        // A list that names what isn't there is no reason to stop.
        var lost = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(list.Projects))!; lost["SelectedProjectId"] = JsonSerializer.SerializeToElement(Guid.NewGuid());
        File.WriteAllText(list.Projects, JsonSerializer.Serialize(lost));
        said = Said(() => { using var store = new CodeStore(list.Folder, lazy: true); check(store.Projects.Count == 2 && store.Unreadable.Count == 0 && store.SelectedProject != null, "A list whose chosen project is gone starts with another one"); });
        check(said == "", "Mason starts with such a list " + said);

        // A terminal: the newest session that can be read, and the damaged one named when there is none.
        var home = Path.Combine(root, "terminal"); var folder = Directory.CreateDirectory(Path.Combine(root, "terminal project")).FullName;
        CodeSession older, newer;
        using (var store = CodeTerminalStores.Open(home, folder))
        {
            CodeSession Used(string title) { var s = store.New(folder); s.Title = title; s.Turns.Add(new CodeTurn { Role = "user", Text = title }); s.Updated = DateTimeOffset.UtcNow; store.Save(s); Thread.Sleep(15); return s; }
            older = Used("Older"); newer = Used("Newer");
        }
        string At(CodeSession s) => Directory.EnumerateFiles(home, s.Id.ToString("N") + ".json", SearchOption.AllDirectories).Single();
        void Break(CodeSession s) { var path = At(s); var time = File.GetLastWriteTimeUtc(path); File.WriteAllBytes(path, Damaged); File.SetLastWriteTimeUtc(path, time); }
        Break(newer);
        said = Said(() => { var resumed = CodeTerminalStores.Resume(home, folder, ""); using (resumed.Store) check(resumed.Session.Title == "Older" && resumed.Store.Unreadable.Count == 1, "mason --resume takes the newest session that can be read"); });
        check(said == "", "mason starts with a damaged session " + said);
        Break(older);
        said = Said(() => CodeTerminalStores.Resume(home, folder, ""));
        check(said == "ArgumentException: No saved session to resume in this folder.\n2 sessions could not be read: " + string.Join(", ", new[] { newer, older }.Select(s => s.Id.ToString("N") + ".json").Order()), "With only damaged ones it says which");
    }
}

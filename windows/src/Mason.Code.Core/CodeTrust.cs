using System.ComponentModel;
using System.Text.Json;

namespace Mason.Code;

/// <summary>The folders the user trusts Mason to work in (docs/design/review-fixes.md §4). A project's own files can run
/// programs and steer the model, so Mason asks once per folder before it works there, as Codex and Claude Code do. The
/// answers are kept in trusted-folders.json in Mason's data folder, which the app and mason share. The same rules and words
/// as macOS (Trust.swift) and Linux (trust.cpp).</summary>
public static class CodeTrust
{
    public const string FileName = "trusted-folders.json";
    public const string Title = "Trust this folder?";
    public const string Text = "Mason can edit files and run commands here, and follows the project's own instructions, workflows and hooks. Continue only if you made this project or trust where it came from.";
    public const string Accept = "Trust this folder", Cancel = "Cancel", Leave = "Leave";
    /// <summary>Said once by a run nobody was asked about, when it went on without parts of the project.</summary>
    public const string LeftOut = "This folder isn't trusted yet, so its workflows, hooks and imports were left out. Open it in mason once, or add --trust.";
    /// <summary>The activity that carries <see cref="LeftOut"/> in the session, for a run nobody watches.</summary>
    public const string LeftOutTool = "folder_not_trusted";

    sealed record Saved(int Version, List<string>? Folders);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    /// <summary>Answers that could not be saved. They count until Mason closes.</summary>
    static readonly HashSet<(string DataHome, string Folder)> unsaved = [];

    /// <summary>Whether the user trusts this folder: it or a folder it is in was trusted, or Mason made it for a project that is.</summary>
    public static bool Trusted(string dataHome, string folder)
    {
        string declared = Declared(ProjectOf(dataHome, folder)), real = Real(declared);
        lock (unsaved) if (unsaved.Any(u => u.DataHome == Declared(dataHome) && CodePaths.Within(u.Folder, real))) return true;
        // A folder on another computer is kept as it was written when that computer could not be asked (see Known).
        return Load(dataHome)?.Any(known => CodePaths.Within(known, real) || CodePaths.OnNetwork(declared) && CodePaths.Within(known, declared)) == true;
    }

    /// <summary>Keeps the user's yes. Returns a line to show when that did not go as usual, else null.</summary>
    public static string? Trust(string dataHome, string folder)
    {
        var real = Real(ProjectOf(dataHome, folder)); string? note = null;
        try
        {
            ModelRecords.WithFileLock(dataHome, FileName, () =>
            {
                var folders = Load(dataHome);
                if (folders == null)
                {
                    // A list that can't be read may name folders trusted before: it is kept, never written over.
                    var kept = Path.Combine(dataHome, Path.GetFileNameWithoutExtension(FileName) + "-unreadable-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json");
                    File.Move(Path.Combine(dataHome, FileName), kept);
                    note = "Mason couldn't read its list of trusted folders and started a new one. The old list is kept as " + kept + ".";
                    folders = [];
                }
                if (folders.Any(known => CodePaths.Within(known, real))) return;
                folders.Add(real);
                Save(dataHome, folders);
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            lock (unsaved) unsaved.Add((Declared(dataHome), real));
            return "Mason couldn't save that you trust this folder, so it asks again next time. " + e.Message;
        }
        return note;
    }

    /// <summary>A copy Mason makes beside a project (a fork, an experiment) is trusted when the project is.</summary>
    public static void TrustCopy(string dataHome, string project, string copy) { if (Trusted(dataHome, project)) Trust(dataHome, copy); }

    /// <summary>A project removed from Mason is asked about again when it comes back.</summary>
    public static void Forget(string dataHome, string folder)
    {
        string declared = Declared(folder), real = Real(folder);
        bool Same(string known) => known.Equals(real, StringComparison.OrdinalIgnoreCase) || known.Equals(declared, StringComparison.OrdinalIgnoreCase);
        lock (unsaved) unsaved.RemoveWhere(u => u.DataHome == Declared(dataHome) && Same(u.Folder));
        if (Load(dataHome)?.Any(Same) != true) return;
        ModelRecords.WithFileLock(dataHome, FileName, () =>
        {
            if (Load(dataHome) is { } folders && folders.RemoveAll(Same) > 0) Save(dataHome, folders);
        });
    }

    /// <summary>The project a folder in Mason's own data folder was made for (a background run's copy), else the folder itself:
    /// the folder to ask about.</summary>
    public static string ProjectOf(string dataHome, string folder)
    {
        var real = Real(folder);
        if (!CodePaths.Within(Real(dataHome), real)) return folder;
        // Mason's own record says where the copy came from; what is inside the copy could have been changed by a run.
        var tasks = new LocalTasks(dataHome);
        foreach (var id in tasks.Everything())
            try
            {
                if (tasks.Spec(id) is { Project: { Length: > 0 } project } spec && CodePaths.Within(Real(spec.Workspace), real)) return project;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or JsonException) { }
        return folder;
    }

    /// <summary>Run when Mason starts, before it opens anything. The first time, the projects Mason already knows are trusted,
    /// so nobody is asked about a folder they have worked in; after that the file exists and this does nothing.</summary>
    public static void FirstStart(string dataHome)
    {
        if (File.Exists(Path.Combine(dataHome, FileName))) return;
        try
        {
            ModelRecords.WithFileLock(dataHome, FileName, () =>
            {
                // The app and mason can start at the same time: the first one to get here writes the list.
                if (!File.Exists(Path.Combine(dataHome, FileName))) Save(dataHome, Known(dataHome));
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* Mason asks about each folder, and tries again at its next start. */ }
    }

    /// <summary>The folders Mason already works in: the app's and mason's projects, their sessions' folders and the schedules'.
    /// The home folder and a drive's root are left out, because trusting those covers everything inside.</summary>
    static List<string> Known(string dataHome)
    {
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase); string own = Real(dataHome), home = Real(CodeInstructions.Home);
        void Add(string? folder)
        {
            if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder)) return;
            // Another computer may be off, and Mason would wait for it here; its folders are kept as they were written.
            var real = CodePaths.OnNetwork(folder) ? Declared(folder) : Real(folder);
            if (!CodePaths.Within(real, home) && !CodePaths.Within(own, real) && Path.GetDirectoryName(real) != null) found.Add(real);
        }
        void AddStore(string store)
        {
            var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                using var saved = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(store, "code-projects.json")));
                IEnumerable<string?> Folders(string list) => saved.RootElement.TryGetProperty(list, out var projects) ? projects.EnumerateArray().Select(p => p.GetProperty("Workspace").GetString()) : [];
                foreach (var folder in Folders("RemovedProjects")) if (folder != null) removed.Add(Declared(folder));
                foreach (var folder in Folders("Projects")) Add(folder);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException) { }
            foreach (var session in CodeStore.ReadIndex(store) ?? []) if (!removed.Contains(Declared(session.ListedUnder))) Add(session.ListedUnder);
        }
        AddStore(dataHome);
        try { foreach (var store in Directory.EnumerateDirectories(Path.Combine(dataHome, "cli"))) AddStore(store); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        foreach (var schedule in CodeSchedules.Load(dataHome)) Add(schedule.Workspace);
        return [.. found.Order(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>The saved folders: none when nothing was saved yet, null when the file is there and can't be read.</summary>
    static List<string>? Load(string dataHome)
    {
        for (int attempt = 0; ; attempt++)
            try
            {
                using var file = new FileStream(Path.Combine(dataHome, FileName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return JsonSerializer.Deserialize<Saved>(file, Json)?.Folders?.Where(f => !string.IsNullOrWhiteSpace(f)).ToList();
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return []; }
            catch (JsonException) { return null; }
            // The other program may be replacing the file at this moment.
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { if (attempt == 10) return null; Thread.Sleep(20); }
    }

    static void Save(string dataHome, List<string> folders)
    {
        for (int attempt = 0; ; attempt++)
            try { ModelRecords.WriteAtomic(Path.Combine(dataHome, FileName), JsonSerializer.Serialize(new Saved(1, folders), Json)); return; }
            // Windows refuses to replace a file for the moment another program is reading it.
            catch (Exception e) when (attempt < 20 && e is IOException or UnauthorizedAccessException) { Thread.Sleep(25); }
    }

    static string Declared(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
    /// <summary>The folder with links followed; as written when it can't be opened now.</summary>
    static string Real(string folder)
    {
        try { return CodePaths.Physical(folder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception) { return Declared(folder); }
    }
}

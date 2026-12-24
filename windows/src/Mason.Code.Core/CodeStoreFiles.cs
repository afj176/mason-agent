namespace Mason.Code;

/// <summary>One damaged file never hides the others (docs/design/review-fixes.md §25). A session that can't be read is left out
/// and named where the user looks for sessions; a project list that can't be read is put aside under another name and made
/// again from the sessions. Neither file is ever changed or deleted.</summary>
public sealed partial class CodeStore
{
    readonly SortedSet<string> unreadable = new(StringComparer.OrdinalIgnoreCase);
    string? damagedProjects;

    /// <summary>What could not be read, one line each: "1 session could not be read: NAME.json". Empty when all is well.</summary>
    public IReadOnlyList<string> Unreadable
    {
        get
        {
            string[] names; lock (loading) names = [.. unreadable];
            var lines = new List<string>();
            if (names.Length > 0) lines.Add(names.Length == 1 ? "1 session could not be read: " + names[0] : names.Length + " sessions could not be read: " + string.Join(", ", names));
            if (damagedProjects is { } projects) lines.Add("The project list could not be read: " + projects);
            return lines;
        }
    }
    /// <summary>The files <see cref="Unreadable"/> names.</summary>
    public IReadOnlyList<string> UnreadableFiles
    {
        get
        {
            var files = new List<string>();
            lock (loading) files.AddRange(unreadable.Select(name => Path.Combine(directory, name)));
            if (damagedProjects is { } projects) files.Add(Path.Combine(Root, projects));
            return files;
        }
    }

    /// <summary>The session in a file, or null when it can't be read, and then it is listed no more.</summary>
    CodeSession? TryLoad(string path)
    {
        try { return LoadFile(path); }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            lock (loading) unreadable.Add(Path.GetFileName(path));
            if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id)) lock (indexLock) index.Remove(id);
            return null;
        }
    }

    /// <summary>The session as a file holds it: without its oldest pictures when it has grown too large.</summary>
    internal static CodeSession Fitting(CodeSession session) => CodeJournal.Fitting(session, Json);

    /// <summary>Before the project list is written again, the one that can't be read gets a name of its own.</summary>
    void PutAsideDamagedProjects()
    {
        if (damagedProjects != Path.GetFileName(ProjectPath) || !File.Exists(ProjectPath)) return;
        for (int number = 1; ; number++)
        {
            var name = "code-projects.damaged" + (number == 1 ? "" : "-" + number) + ".json";
            if (File.Exists(Path.Combine(Root, name))) continue;
            File.Move(ProjectPath, Path.Combine(Root, name)); damagedProjects = name; return;
        }
    }
}

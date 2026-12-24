using System.Collections.Concurrent;

namespace Mason.Code;

/// <summary>The programs Mason starts for itself: Git, ripgrep, Node, Python, pdftotext, a shell. They are looked for on PATH,
/// but none of them comes out of the project (docs/design/review-fixes.md §4). PATH can lead into it, as node_modules\.bin or an
/// active Python environment does, and what lies there came with the project. What a command of the model finds is not decided
/// here.</summary>
public static class CodePrograms
{
    /// <summary>File Explorer by its full path: Windows looks for a bare name where Mason was started first, which can be a project.</summary>
    public static readonly string Explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

    static string Folders => Environment.GetEnvironmentVariable("PATH") ?? "";
    static readonly ConcurrentDictionary<(string Name, string Folders), string[]> seen = new();

    /// <summary>Every program of these names on PATH, by its full path. A folder that isn't named in full is passed over: it would
    /// be looked for where Mason was started.</summary>
    internal static IEnumerable<string> OnPath(params string[] names)
    {
        foreach (var folder in Folders.Split(Path.PathSeparator).Select(f => f.Trim().Trim('"')).Where(Path.IsPathFullyQualified))
            foreach (var name in names)
            {
                string program;
                try { program = Path.GetFullPath(Path.Combine(folder, name)); }
                catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
                if (File.Exists(program)) yield return program;
            }
    }

    /// <summary>The first program of this name on PATH that didn't come with the project, or null.</summary>
    public static string? Find(string name, string? project) => OnPath(name).FirstOrDefault(p => !FromProject(p, project));

    /// <summary>The same for a program that is needed again and again: PATH is gone through once.</summary>
    internal static string? Known(string name, string? project) => seen.GetOrAdd((name, Folders), _ => OnPath(name).ToArray()).FirstOrDefault(p => !FromProject(p, project));

    /// <summary>Whether a program came with the project: it lies there, or a link leads there. Your home folder and a whole drive
    /// came from nobody, so the programs in them are yours also while Mason works there.</summary>
    public static bool FromProject(string program, string? project)
    {
        if (string.IsNullOrWhiteSpace(project)) return false;
        program = Path.GetFullPath(program);
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), leads = CodePaths.Follow(program);
        return Belonging(Path.TrimEndingDirectorySeparator(Path.GetFullPath(project)))
            .Where(folder => folder != Path.GetPathRoot(folder) && !(home.Length > 0 && CodePaths.Within(folder, home)))
            .Any(folder => CodePaths.Within(folder, program) || CodePaths.Within(CodePaths.Follow(folder), leads));
    }

    /// <summary>The project, the repository it lies in, and for a worktree the folder it was made from.</summary>
    static IEnumerable<string> Belonging(string project)
    {
        yield return project;
        for (var at = project; at != null; at = Path.GetDirectoryName(at))
        {
            var git = Path.Combine(at, ".git");
            if (Directory.Exists(git)) { yield return at; yield break; }
            if (!File.Exists(git)) continue;
            yield return at;
            string? made = null;
            try { made = File.ReadLines(git).FirstOrDefault(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            // "gitdir: C:/work/site/.git/worktrees/task"
            if (made?.Replace('\\', '/') is { } line && line.StartsWith("gitdir:", StringComparison.Ordinal) && line.LastIndexOf("/.git/worktrees/", StringComparison.OrdinalIgnoreCase) is > 7 and var end)
                yield return Path.GetFullPath(Path.Combine(at, line[7..end].Trim()));
            yield break;
        }
    }
}

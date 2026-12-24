namespace Mason.Code;

/// <summary>Which files an AGENTS.md or CLAUDE.md may bring into the prompt (docs/design/review-fixes.md §4). @path in a
/// project's file reads files inside the project, after links are followed, and none while the folder isn't trusted; in a
/// personal file it reads files in the user's own folders. A protected file (.env, a private key, Git's own files) is never
/// read, and each file is read once. The same rules and words as macOS (Imports.swift) and Linux (imports.cpp).</summary>
internal sealed class CodeImports(string project, bool trusted)
{
    public const string OutsideProject = "outside the project", OutsideYours = "outside your folders", Protected = "a protected file", NotTrusted = "this folder isn't trusted";
    readonly string root = CodePaths.Follow(project);
    readonly HashSet<string> read = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A file was left out only because the folder isn't trusted.</summary>
    public bool LeftOut { get; private set; }

    /// <summary>The file @target in <paramref name="from"/> stands for, or why it is not read; neither when there is no such
    /// file or the prompt has it already.</summary>
    public (string? File, string? Refused) Find(string target, string from, bool personal)
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(from))!, full;
        try { full = Path.GetFullPath(target.StartsWith("~/", StringComparison.Ordinal) ? Path.Combine(CodeInstructions.Home, target[2..]) : Path.Combine(folder, target)); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return default; }
        folder = CodePaths.Follow(folder);
        // A file above the project (the repository's own AGENTS.md) names files below its own folder.
        string[] allowed = personal ? [CodePaths.Follow(CodeInstructions.Home), folder] : [CodePaths.Within(root, folder) ? root : folder];
        // A path on another computer is refused before that computer hears of it.
        var real = CodePaths.OnNetwork(full) && !allowed.Any(a => CodePaths.Within(a, full)) ? full : CodePaths.Follow(full);
        var inside = allowed.FirstOrDefault(a => CodePaths.Within(a, real));
        if (inside == null) return CodePaths.OnNetwork(real) || File.Exists(real) ? (null, personal ? OutsideYours : OutsideProject) : default;
        if (!File.Exists(real)) return default;
        if (Guarded(real, inside)) return (null, Protected);
        if (!personal && !trusted) { LeftOut = true; return (null, NotTrusted); }
        return read.Add(real) ? (real, null) : default;
    }

    /// <summary>Whether to read an instructions file itself, once. A project's may be a link: one that stays inside is read,
    /// one that leads elsewhere only once the folder is trusted, and one to a protected file never.</summary>
    public bool Open(string file, bool personal)
    {
        string folder = CodePaths.Follow(Path.GetDirectoryName(file)!), real = CodePaths.Follow(file);
        if (!personal && !real.Equals(Path.Combine(folder, Path.GetFileName(file)), StringComparison.OrdinalIgnoreCase))
        {
            var inside = CodePaths.Within(root, real) ? root : CodePaths.Within(folder, real) ? folder : null;
            if (Guarded(real, inside ?? "") || inside == null && CodePaths.OnNetwork(real)) return false;
            if (inside == null && !trusted) { LeftOut |= File.Exists(real); return false; }
        }
        return read.Add(real);
    }

    static bool Guarded(string real, string inside) => real[inside.Length..].Split(Path.DirectorySeparatorChar).Any(CodeWorkspace.Forbidden);
}

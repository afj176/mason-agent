namespace Mason.Code;

/// <summary>
/// Saved rules for edits (docs/design/review-fixes.md §1). A rule names a file of the project or a folder that holds it,
/// and every file an edit touches is looked up: one denied file refuses all of it, and nothing is asked only when all of
/// them are allowed.
/// </summary>
public static class CodeEditRules
{
    /// <summary>The tool a rule for edits is kept under. It answers for every tool that writes a file; a rule kept under one
    /// of those tools allows only that one.</summary>
    public const string Tool = "edits";

    public static bool IsEditTool(string tool) => tool == Tool || CodeSchema.Canonical(tool) is "edit_file" or "write_file";

    /// <summary>What the saved rules say about an edit of these files, deny first. The offer is the folder of the first
    /// file without a rule, or the file itself when it is in the project folder.</summary>
    public static CodeRuleVerdict Judge(IEnumerable<CodeApprovalRule> rules, string tool, string project, IReadOnlyList<string> files, CodeRuleLookups? lookups = null)
    {
        lookups ??= CodeRuleLookups.Here;
        var known = rules.Where(r => r.Tool == "*" || IsEditTool(r.Tool)).Select(r => (Rule: r, Names: Clean(r.Subject))).ToList();
        // A rule that names nothing can refuse everything, but it allows nothing.
        var denied = known.Where(r => !r.Rule.Allow).ToList();
        var allowed = known.Where(r => r.Rule.Allow && r.Names.Length > 0 && (r.Rule.Tool is "*" or Tool || CodeSchema.Canonical(r.Rule.Tool) == CodeSchema.Canonical(tool))).ToList();
        // A file can have a second, short name on Windows. Both have to pass.
        var root = lookups.Real(Path.GetFullPath(project)); var paths = files.Select(Clean).ToList();
        var real = paths.Select(p => Clean(Path.GetRelativePath(root, lookups.Real(Path.GetFullPath(p, Path.GetFullPath(project)))))).ToList();
        foreach (var (rule, names) in denied)
            if (names.Length == 0 || paths.Concat(real).Any(p => Holds(names, p))) return new(CodeRuleAnswer.Deny, rule);
        CodeApprovalRule? first = null;
        for (int i = 0; i < paths.Count; i++)
        {
            var rule = allowed.FirstOrDefault(r => Holds(r.Names, paths[i]) && Holds(r.Names, real[i])).Rule;
            // Behind a link a rule for the path alone would never answer.
            if (rule == null) return new(CodeRuleAnswer.Ask, Offer: Offer(paths[i]) is { } offer && Holds(Clean(offer), real[i]) ? offer : null);
            first ??= rule;
        }
        return first == null ? new(CodeRuleAnswer.Ask) : new(CodeRuleAnswer.Allow, first);
    }

    static bool Holds(string names, string path) =>
        path.Equals(names, StringComparison.OrdinalIgnoreCase) || path.StartsWith(names + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>A path of the project with / and without ./ and ..; one that leaves the project keeps its .. and matches nothing.</summary>
    internal static string Clean(string path)
    {
        var parts = new List<string>();
        foreach (var part in path.Trim().Replace('\\', '/').Split('/'))
        {
            if (part is "" or ".") continue;
            if (part == ".." && parts.Count > 0 && parts[^1] != "..") parts.RemoveAt(parts.Count - 1);
            else parts.Add(part);
        }
        return string.Join('/', parts);
    }

    static bool Leaves(string clean) => clean == ".." || clean.StartsWith("../", StringComparison.Ordinal);

    static string? Offer(string path)
    {
        if (path.Length == 0 || Leaves(path)) return null;
        int slash = path.LastIndexOf('/');
        return slash > 0 ? path[..(slash + 1)] : path;
    }

    /// <summary>The path of a new rule as it is kept: from the project, with /, and with one at the end of a folder. Or why
    /// it can't be a rule.</summary>
    public static (string Path, string? Problem) Read(string typed, string project)
    {
        const string example = ", such as secrets/.";
        var path = typed.Trim();
        if (path.Length > 1 && path[0] is '"' or '\'' && path[^1] == path[0]) path = path[1..^1].Trim();
        if (path.Length == 0) return ("", "Type a file or a folder in the project" + example);
        if (path.Length > CodeCommandRules.MaxRule) return ("", "A rule can have up to " + CodeCommandRules.MaxRule + " characters.");
        if (path.Any(char.IsControl)) return ("", "Put the rule on one line.");
        if (path.AsSpan().IndexOfAny("*?") >= 0) return ("", "A rule covers everything in the folder it names. Leave out the *.");
        project = Path.TrimEndingDirectorySeparator(Path.GetFullPath(project));
        if (Path.IsPathFullyQualified(path))
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (!CodeCommandRules.Within(project, full)) return ("", "That is outside the project. Name a file or a folder in it" + example);
            path = Path.GetRelativePath(project, full) + (path[^1] is '/' or '\\' ? "/" : "");
        }
        var clean = Clean(path);
        if (clean.Length == 0) return ("", "That is the whole project. Name a file or a folder in it" + example);
        if (Path.IsPathRooted(path) || clean.Contains(':') || Leaves(clean))
            return ("", "That is outside the project. Name a file or a folder in it" + example);
        return (path[^1] is '/' or '\\' || Directory.Exists(Path.Combine(project, clean)) ? clean + "/" : clean, null);
    }
}

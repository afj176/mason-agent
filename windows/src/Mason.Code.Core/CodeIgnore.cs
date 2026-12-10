using System.Text;
using System.Text.RegularExpressions;

namespace Mason.Code;

/// <summary>The one ignore engine (docs/design/harness-parity.md §1), as on Linux and macOS: nested .gitignore files,
/// .git/info/exclude, the global git excludes file and .masonignore, with git's rules (last match wins, ! negates, a
/// trailing / means a folder, a / inside anchors to the file's folder, ** crosses folders). It filters listing, search
/// and the repository map; it never blocks reading or editing a path the model names. Matching ignores case, as git
/// does on Windows (core.ignorecase).</summary>
public sealed class CodeIgnore
{
    internal sealed record Rule(string Base, Regex Match, bool Negate, bool DirectoryOnly, bool Anchored);

    readonly string root;
    readonly List<Rule> global = [];
    readonly Dictionary<string, List<Rule>> folders = new(StringComparer.OrdinalIgnoreCase);
    readonly object gate = new();

    public CodeIgnore(string root)
    {
        this.root = root;
        foreach (var file in new[] { GlobalExcludes(), Path.Combine(root, ".git", "info", "exclude") })
            if (file != null) global.AddRange(Parse(ReadOrEmpty(file), ""));
    }

    /// <summary>Whether a project-relative path ("/" or "\" separated) is ignored. A path under an ignored folder is ignored too.</summary>
    public bool Ignored(string relative, bool directory)
    {
        var parts = relative.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var walked = "";
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i] == ".") continue;
            walked = walked.Length == 0 ? parts[i] : walked + "/" + parts[i];
            if (IgnoredHere(walked, i + 1 == parts.Length ? directory : true)) return true;
        }
        return false;
    }

    /// <summary>Only this path, not its folders: for a walk that already skipped ignored folders.</summary>
    public bool IgnoredHere(string relative, bool directory)
    {
        relative = relative.Replace('\\', '/').Trim('/');
        bool? decided = null;
        foreach (var rule in global) if (Matches(rule, relative, directory)) decided = !rule.Negate;
        // Each folder from the project down to the path's own; deeper files win.
        var parts = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var folder = "";
        for (int i = 0; i <= parts.Length - 1; i++)
        {
            foreach (var rule in RulesIn(folder)) if (Matches(rule, relative, directory)) decided = !rule.Negate;
            if (i + 1 < parts.Length) folder = folder.Length == 0 ? parts[i] : folder + "/" + parts[i];
            else break;
        }
        return decided ?? false;
    }

    List<Rule> RulesIn(string folder)
    {
        lock (gate)
        {
            if (folders.TryGetValue(folder, out var found)) return found;
            var where = folder.Length == 0 ? root : Path.Combine(root, folder.Replace('/', Path.DirectorySeparatorChar));
            var rules = Parse(ReadOrEmpty(Path.Combine(where, ".gitignore")), folder);
            // .masonignore comes after .gitignore, so it can add to it and take things out of it.
            rules.AddRange(Parse(ReadOrEmpty(Path.Combine(where, ".masonignore")), folder));
            folders[folder] = rules;
            return rules;
        }
    }

    static bool Matches(Rule rule, string relative, bool directory)
    {
        if (rule.DirectoryOnly && !directory) return false;
        var subject = relative;
        if (rule.Base.Length > 0)
        {
            if (!relative.StartsWith(rule.Base + "/", StringComparison.OrdinalIgnoreCase)) return false;
            subject = relative[(rule.Base.Length + 1)..];
        }
        if (!rule.Anchored)
        {
            int slash = subject.LastIndexOf('/');
            if (slash >= 0) subject = subject[(slash + 1)..];
        }
        return rule.Match.IsMatch(subject);
    }

    /// <summary>Reads rules in gitignore syntax, for a file in folder <paramref name="baseFolder"/> ("" for the project).</summary>
    internal static List<Rule> Parse(string text, string baseFolder)
    {
        var rules = new List<Rule>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.EndsWith('\r') ? raw[..^1] : raw;
            // Trailing spaces go unless escaped.
            while (line.Length > 0 && line[^1] == ' ' && !(line.Length > 1 && line[^2] == '\\')) line = line[..^1];
            if (line.Length == 0 || line[0] == '#') continue;
            bool negate = false, directoryOnly = false, anchored = false;
            if (line[0] == '!') { negate = true; line = line[1..]; }
            else if (line[0] == '\\' && line.Length > 1 && line[1] is '#' or '!') line = line[1..];
            if (line.EndsWith('/')) { directoryOnly = true; line = line[..^1]; }
            if (line.Length == 0) continue;
            if (line.Contains('/')) anchored = true;
            if (line[0] == '/') line = line[1..];
            if (line.StartsWith("**/", StringComparison.Ordinal)) anchored = true;
            if (line.Length == 0) continue;
            Regex match;
            try { match = new Regex("^(?:" + ToRegex(line) + ")$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline); }
            catch (ArgumentException) { continue; }
            rules.Add(new(baseFolder, match, negate, directoryOnly, anchored));
        }
        return rules;
    }

    /// <summary>A gitignore glob as a regular expression over a path relative to the rule's folder.</summary>
    static string ToRegex(string glob)
    {
        var output = new StringBuilder();
        for (int i = 0; i < glob.Length; i++)
        {
            char c = glob[i];
            if (c == '*')
            {
                if (i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    bool slashAfter = i + 2 < glob.Length && glob[i + 2] == '/';
                    bool atStart = i == 0 || glob[i - 1] == '/';
                    if (atStart && slashAfter) { output.Append("(?:.*/)?"); i += 2; }
                    else { output.Append(".*"); i += 1; }
                }
                else output.Append("[^/]*");
            }
            else if (c == '?') output.Append("[^/]");
            else if (c == '[')
            {
                int close = glob.IndexOf(']', i + 1);
                if (close < 0) { output.Append("\\["); continue; }
                var inside = glob[(i + 1)..close];
                if (inside.StartsWith('!')) inside = "^" + inside[1..];
                output.Append('[').Append(inside.Replace("\\", "\\\\").Replace("[", "\\[")).Append(']');
                i = close;
            }
            else if (c == '\\' && i + 1 < glob.Length) output.Append(Regex.Escape(glob[++i].ToString()));
            else output.Append(Regex.Escape(c.ToString()));
        }
        return output.ToString();
    }

    static string ReadOrEmpty(string file)
    {
        try { return File.Exists(file) && new FileInfo(file).Length < 4 * 1024 * 1024 ? File.ReadAllText(file) : ""; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    /// <summary>core.excludesFile from the user's git configuration, else git's default (%XDG_CONFIG_HOME%\git\ignore, or
    /// ~/.config/git/ignore).</summary>
    internal static string? GlobalExcludes() => GlobalExcludes(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } profile ? profile : Environment.GetEnvironmentVariable("HOME") ?? "",
        Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"));
    internal static string? GlobalExcludes(string home, string? xdg)
    {
        var config = string.IsNullOrEmpty(xdg) ? Path.Combine(home, ".config") : xdg;
        foreach (var file in new[] { Path.Combine(home, ".gitconfig"), Path.Combine(config, "git", "config") })
        {
            bool core = false;
            foreach (var raw in ReadOrEmpty(file).Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith('[')) core = line.Equals("[core]", StringComparison.OrdinalIgnoreCase);
                else if (core && line.StartsWith("excludesfile", StringComparison.OrdinalIgnoreCase))
                {
                    int equals = line.IndexOf('=');
                    if (equals < 0) continue;
                    var value = line[(equals + 1)..].Trim();
                    if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') value = value[1..^1].Replace("\\\\", "\\");
                    if (value.StartsWith("~/", StringComparison.Ordinal) || value.StartsWith("~\\", StringComparison.Ordinal)) value = Path.Combine(home, value[2..]);
                    return value.Length == 0 ? null : value;
                }
            }
        }
        return Path.Combine(config, "git", "ignore");
    }
}

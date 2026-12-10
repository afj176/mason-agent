using System.Text;
using System.Text.RegularExpressions;

namespace Mason.Code;

/// <summary>One requested replacement: old_text, new_text and whether every match is replaced.</summary>
public sealed record CodeEdit(string OldText, string NewText, bool ReplaceAll = false);

/// <summary>Edits that forgive and inform (docs/design/harness-speed.md §3), the same on Windows, macOS and Linux.
/// old_text is tried exactly, then with CRLF/LF normalised, then ignoring trailing whitespace per line, then ignoring
/// leading indentation. A failed match shows the closest lines; several matches say where. Results show the changed
/// region, numbered, with 3 lines of context.</summary>
public static class CodeEdits
{
    public const string WhitespaceNote = "matched ignoring whitespace";
    /// <summary>Lines of a result's changed region shown to the model before the rest is summarised.</summary>
    public const int RegionLines = 60;

    /// <summary>Applies every edit to <paramref name="content"/> in memory. All edits validate before anything changes;
    /// a failure throws <see cref="CodeSnippetMismatchException"/> with the model-facing explanation.</summary>
    public static (string Content, bool Whitespace) Apply(string path, string content, IReadOnlyList<CodeEdit> edits)
    {
        if (edits.Count is < 1 or > 32) throw new ArgumentException("Apply 1–32 replacements per file.");
        string newline = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var spans = new List<(int Start, int Length, string Text, int Index)>();
        bool whitespace = false;
        for (int index = 0; index < edits.Count; index++)
        {
            var edit = edits[index];
            string label = edits.Count > 1 ? $"Edit {index + 1}: " : "";
            if (edit.OldText.Length == 0)
            {
                if (content.Length == 0 && edits.Count == 1) { spans.Add((0, 0, Lines(edit.NewText, newline), index)); continue; }
                throw new CodeSnippetMismatchException(label + $"old_text is empty, but {path} is not. Copy the text to replace from the file.");
            }
            var found = Find(content, edit, newline, out bool loose);
            if (found.Count == 0) throw new CodeSnippetMismatchException(label + NotFound(path, content, edit.OldText));
            if (found.Count > 1 && !edit.ReplaceAll)
                throw new CodeSnippetMismatchException(label + $"old_text matches {found.Count} places in {path} (lines {string.Join(", ", found.Take(12).Select(f => LineOf(content, f.Start)))}{(found.Count > 12 ? ", …" : "")}). Include more of the surrounding lines so it matches one place, or set replace_all to true to change every one.");
            whitespace |= loose;
            spans.AddRange(found.Select(f => (f.Start, f.Length, f.Text, index)));
        }
        spans.Sort((a, b) => a.Start.CompareTo(b.Start));
        for (int i = 1; i < spans.Count; i++)
            if (spans[i].Start < spans[i - 1].Start + spans[i - 1].Length)
                throw new CodeSnippetMismatchException($"Edits {spans[i - 1].Index + 1} and {spans[i].Index + 1} overlap in {path}. Nothing was written; combine them into one edit.");
        var result = new StringBuilder(content);
        foreach (var span in spans.AsEnumerable().Reverse()) result.Remove(span.Start, span.Length).Insert(span.Start, span.Text);
        var updated = result.ToString();
        if (updated == content) throw new InvalidDataException("The requested edit makes no change. Inspect the file and provide a different implementation or verify it; do not repeat this edit.");
        return (updated, whitespace);
    }

    static string Lines(string text, string newline) => newline == "\r\n" ? text.Replace("\r\n", "\n").Replace("\n", "\r\n") : text.Replace("\r\n", "\n");

    static List<(int Start, int Length, string Text)> Find(string content, CodeEdit edit, string newline, out bool loose)
    {
        loose = false;
        var exact = Occurrences(content, edit.OldText);
        // new_text takes the file's line endings, so a CRLF file never gets LF lines (and the other way round).
        if (exact.Count > 0) { var put = Lines(edit.NewText, newline); return exact.Select(at => (at, edit.OldText.Length, put)).ToList(); }
        // CRLF/LF normalised: the model writes "\n", Windows checkouts are often CRLF (and the other way round).
        string oldText = Lines(edit.OldText, newline), newText = Lines(edit.NewText, newline);
        var normalised = Occurrences(content, oldText);
        if (normalised.Count > 0) return normalised.Select(at => (at, oldText.Length, newText)).ToList();
        // Line by line: trailing whitespace ignored, then leading indentation too.
        var lines = LineSpans(content);
        var wanted = edit.OldText.Replace("\r\n", "\n").Split('\n').ToList();
        bool trailingBreak = wanted.Count > 1 && wanted[^1].Length == 0;
        if (trailingBreak) wanted.RemoveAt(wanted.Count - 1);
        var replacement = edit.NewText.Replace("\r\n", "\n");
        if (trailingBreak && replacement.EndsWith('\n')) replacement = replacement[..^1];
        foreach (var trim in new Func<string, string>[] { s => s.TrimEnd(), s => s.Trim() })
        {
            var starts = new List<int>();
            for (int s = 0; s + wanted.Count <= lines.Count; s++)
            {
                bool all = true;
                for (int k = 0; k < wanted.Count && all; k++) all = trim(content.Substring(lines[s + k].Start, lines[s + k].Length)) == trim(wanted[k]);
                if (all && wanted.Any(w => w.Trim().Length > 0)) { starts.Add(s); s += wanted.Count - 1; }
            }
            if (starts.Count == 0) continue;
            loose = true;
            return starts.Select(s =>
            {
                int start = lines[s].Start, end = lines[s + wanted.Count - 1].Start + lines[s + wanted.Count - 1].Length;
                // Each match is re-indented from its own lines, so replace_all keeps every match's indentation.
                string text = Reindent(Enumerable.Range(0, wanted.Count).Select(k => content.Substring(lines[s + k].Start, lines[s + k].Length)).ToList(), wanted, replacement);
                // Deleting whole lines takes their line break too, so no blank line is left where they were.
                if (edit.NewText.Length == 0)
                {
                    if (end < content.Length && content[end] == '\r') end++;
                    if (end < content.Length && content[end] == '\n') end++;
                    return (start, end - start, "");
                }
                return (start, end - start, Lines(text, newline));
            }).ToList();
        }
        return [];
    }

    /// <summary>When old_text matched only ignoring indentation, new_text moves by the same indentation difference: the
    /// first matched line whose indentation differs gives the difference, and new_text lines indented at least as deep
    /// as that line was written move with it.</summary>
    static string Reindent(IReadOnlyList<string> fileLines, IReadOnlyList<string> oldLines, string text)
    {
        int k = Enumerable.Range(0, oldLines.Count).FirstOrDefault(i => oldLines[i].Trim().Length > 0 && Indent(fileLines[i]) != Indent(oldLines[i]), -1);
        if (k < 0) return text;
        string have = Indent(fileLines[k]), wrote = Indent(oldLines[k]);
        var rows = text.Split('\n');
        for (int i = 0; i < rows.Length; i++)
        {
            if (rows[i].Trim().Length == 0 || !Indent(rows[i]).StartsWith(wrote, StringComparison.Ordinal)) continue;
            if (have.StartsWith(wrote, StringComparison.Ordinal)) rows[i] = have[wrote.Length..] + rows[i];
            else if (wrote.StartsWith(have, StringComparison.Ordinal)) rows[i] = rows[i][(wrote.Length - have.Length)..];
        }
        return string.Join('\n', rows);
    }
    static string Indent(string line) => line[..(line.Length - line.TrimStart().Length)];

    static List<int> Occurrences(string text, string part)
    {
        var at = new List<int>();
        if (part.Length == 0) return at;
        for (int i = text.IndexOf(part, StringComparison.Ordinal); i >= 0; i = text.IndexOf(part, i + part.Length, StringComparison.Ordinal)) at.Add(i);
        return at;
    }
    /// <summary>Each line's start and length without its line break.</summary>
    static List<(int Start, int Length)> LineSpans(string content)
    {
        var spans = new List<(int, int)>(); int start = 0;
        for (int i = 0; i <= content.Length; i++)
        {
            if (i < content.Length && content[i] != '\n') continue;
            int end = i > start && content[i - 1] == '\r' ? i - 1 : i;
            if (i < content.Length || start < content.Length) spans.Add((start, end - start));
            start = i + 1;
        }
        return spans;
    }
    static int LineOf(string content, int index) { int line = 1; for (int i = 0; i < index && i < content.Length; i++) if (content[i] == '\n') line++; return line; }

    /// <summary>No match: the closest lines, numbered (up to 20), so the model can fix its old_text without another read.</summary>
    static string NotFound(string path, string content, string oldText)
    {
        if (CodeWorkspace.LineNumbered(oldText)) return CodeWorkspace.NotFoundMessage(path, oldText);
        var file = content.Replace("\r\n", "\n").Split('\n');
        var wanted = oldText.Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
        if (wanted.Length == 0 || file.Length > 20_000) return $"old_text was not found in {path}. Read the file again and copy the exact text to replace.";
        int best = -1; double bestScore = 0;
        for (int s = 0; s < file.Length; s++)
        {
            double score = 0;
            for (int k = 0; k < wanted.Length && s + k < file.Length; k++) score += Similar(file[s + k].Trim(), wanted[k]);
            if (score > bestScore) { bestScore = score; best = s; }
        }
        if (best < 0 || bestScore < 0.5) return $"old_text was not found in {path}, and no lines are close to it. Read the file again and copy the exact text to replace.";
        int from = Math.Max(0, best - 2), count = Math.Min(20, Math.Max(wanted.Length + 4, 6));
        return $"old_text was not found in {path}. The closest lines are:\n" + Numbered(file, from + 1, count) +
            "\nCopy old_text from these lines exactly (without the line numbers) and try again.";
    }
    /// <summary>0 to 1: shared characters from the start and end, enough to rank candidate lines.</summary>
    static double Similar(string a, string b)
    {
        if (a == b) return 1;
        if (a.Length == 0 || b.Length == 0) return 0;
        int prefix = 0; while (prefix < Math.Min(a.Length, b.Length) && a[prefix] == b[prefix]) prefix++;
        int suffix = 0; while (suffix < Math.Min(a.Length, b.Length) - prefix && a[^(suffix + 1)] == b[^(suffix + 1)]) suffix++;
        return (double)(prefix + suffix) / Math.Max(a.Length, b.Length);
    }

    /// <summary>Lines from <paramref name="first"/> (1-based), "N\ttext", the format read_file returns.</summary>
    public static string Numbered(IReadOnlyList<string> lines, int first, int count)
    {
        var text = new StringBuilder();
        for (int i = Math.Max(1, first); i < first + count && i <= lines.Count; i++) text.Append(i).Append('\t').Append(lines[i - 1]).Append('\n');
        return text.ToString().TrimEnd('\n');
    }
    public static string[] SplitLines(string content)
    {
        var normal = content.Replace("\r\n", "\n");
        if (normal.EndsWith('\n')) normal = normal[..^1];
        return normal.Length == 0 ? [] : normal.Split('\n');
    }

    /// <summary>"+a −r" counts and the changed region of the new text, numbered, with 3 lines of context.</summary>
    public static (int Added, int Removed, string Region) Changes(string? before, string after)
    {
        int added = 0, removed = 0, shown = 0, hidden = 0;
        var region = new StringBuilder();
        foreach (var row in CodeProtocol.Diff(before, after))
        {
            if (row.Kind == '+') added++;
            if (row.Kind == '-') { removed++; continue; }
            if (row.Kind == '@') { if (row.Text.StartsWith("Only", StringComparison.Ordinal)) continue; if (shown < RegionLines) region.Append("…\n"); continue; }
            if (shown >= RegionLines) { hidden++; continue; }
            region.Append(row.After).Append('\t').Append(row.Text).Append('\n'); shown++;
        }
        if (hidden > 0) region.Append($"[{hidden} more lines not shown]\n");
        return (added, removed, region.ToString().TrimEnd('\n'));
    }

    /// <summary>The write or edit result the model reads: path, +a −r, then the changed region.</summary>
    public static string Result(string path, string? before, string after, bool whitespace)
    {
        var (added, removed, region) = Changes(before, after);
        return (before == null ? "Created " : "Edited ") + path + " (+" + added + " −" + removed + ")" +
            (whitespace ? "; old_text " + WhitespaceNote : "") + "." + (region.Length > 0 ? "\n" + region : "");
    }

    /// <summary>A file changed on disk since the model last saw it: nothing is written, and the current text of the
    /// changed region (or the whole file when it is short) comes back so no extra read is needed.</summary>
    public static string Stale(string path, string seen, string current)
    {
        var lines = SplitLines(current);
        string text;
        if (lines.Length <= 200) text = Numbered(lines, 1, lines.Length);
        else text = Changes(seen, current).Region;
        if (text.Length > 60_000) text = text[..60_000] + "\n[clipped]";
        return $"{path} changed since you last read it, so nothing was written. " +
            (lines.Length <= 200 ? "Its current text:" : "The current text where it changed:") + "\n" + text + "\nMake your change against this text.";
    }
}

/// <summary>A glob for search_files and list_files: * and ? within one folder, ** across folders. A glob without a
/// slash matches the file name, so "*.cs" finds C# files anywhere.</summary>
public static class CodeGlob
{
    public static bool Match(string? glob, string relative)
    {
        if (string.IsNullOrWhiteSpace(glob)) return true;
        glob = glob.Trim().Replace('\\', '/');
        relative = relative.Replace('\\', '/');
        string subject = glob.Contains('/') ? relative : relative[(relative.LastIndexOf('/') + 1)..];
        var braces = Regex.Match(glob, @"\{([^{}]*)\}");
        if (braces.Success) return braces.Groups[1].Value.Split(',').Any(choice => Match(glob[..braces.Index] + choice + glob[(braces.Index + braces.Length)..], relative));
        var pattern = "^" + Regex.Escape(glob).Replace(@"\*\*/", "(?:.*/)?").Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]") + "$";
        return Regex.IsMatch(subject, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}

/// <summary>What the sandbox refused, from the paths it recorded (docs/design/sandbox.md §2) or, as a fallback, from signs in
/// the output (harness-speed §6). The harness then asks the user, with only the choices that apply: allow writing to the
/// folder for this project, allow the host for this project, run this command outside the sandbox, or keep it blocked.</summary>
public static class CodeSandboxFailure
{
    /// <summary>Folder: the folder to offer for a refused write, when there is a sensible one.</summary>
    public sealed record Finding(bool Network, string? Host, string Title, string Detail) { public string? Folder { get; init; } }
    public static readonly string[] NetworkChoices = ["Allow internet for this project", "Run outside the sandbox", "Keep blocked"];
    public static readonly string[] BlockedChoices = ["Run outside the sandbox", "Keep blocked"];
    public const string KeptBlocked = "The user kept this blocked.";
    public const string RunOutside = "Run outside the sandbox", KeepBlocked = "Keep blocked";
    const string AllowWritingPrefix = "Allow writing to ", ForThisProject = " for this project";

    /// <summary>The choices for a finding, in order, the last one keeping it blocked. A network finding offers its host
    /// (or the internet) only when commands do not already ask per host.</summary>
    public static string[] Choices(Finding finding, bool commandsAsk)
    {
        if (finding.Folder is { } folder) return [AllowWritingPrefix + folder + ForThisProject, RunOutside, KeepBlocked];
        if (finding.Network && !commandsAsk) return [finding.Host is { Length: > 0 } host ? "Allow " + host + ForThisProject : NetworkChoices[0], RunOutside, KeepBlocked];
        return BlockedChoices;
    }
    /// <summary>The folder a picked "Allow writing to … for this project" names, or null.</summary>
    public static string? AllowedFolder(string choice) =>
        choice.StartsWith(AllowWritingPrefix, StringComparison.Ordinal) && choice.EndsWith(ForThisProject, StringComparison.Ordinal) ? choice[AllowWritingPrefix.Length..^ForThisProject.Length] : null;
    /// <summary>Whether a picked choice allows the internet or a host for this project.</summary>
    public static bool AllowsNetwork(string choice) => AllowedFolder(choice) == null && choice.StartsWith("Allow ", StringComparison.Ordinal) && choice.EndsWith(ForThisProject, StringComparison.Ordinal);

    static readonly Regex NetworkSigns = new(@"Unable to load the service index|ENOTFOUND|EAI_AGAIN|Failed to establish a new connection|Could not resolve host|Temporary failure in name resolution|No such host is known|Network is unreachable|getaddrinfo failed|Name or service not known|ECONNREFUSED|ETIMEDOUT|ECONNRESET|ProxyError|Cannot connect to proxy|tunneling socket could not be established|ERR_PROXY|Could not connect to|Unable to connect to the remote server",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex WriteSigns = new(@"(?:Access to the path '(?<path>[^']+)' is denied|EACCES: permission denied, (?:open|mkdir|scandir) '(?<path>[^']+)'|EPERM: operation not permitted, (?:open|mkdir) '(?<path>[^']+)'|PermissionError: \[(?:Errno 13|WinError 5)\][^'\r\n]*'(?<path>[^']+)')",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex Hosts = new(@"(?:https?://)(?<host>[A-Za-z0-9.-]+\.[A-Za-z]{2,})|(?:ENOTFOUND|EAI_AGAIN|resolve host:?|host '?|getaddrinfo \w+ )\s*'?(?<host>[A-Za-z0-9.-]+\.[A-Za-z]{2,})", RegexOptions.CultureInvariant);

    /// <summary>A finding for a failed sandboxed command's output, or null when nothing points at the sandbox.</summary>
    /// <summary>Exit codes Windows gives a program the sandbox would not let start: access denied
    /// (0xC0000022) and a DLL that could not initialise (0xC0000142).</summary>
    public static bool CouldNotStart(int exitCode) => exitCode is unchecked((int)0xC0000022) or unchecked((int)0xC0000142);

    /// <summary>Signs in a failed command's output that it was refused access, without naming the path.</summary>
    static readonly Regex DenialSigns = new(@"Access is denied|Access to the path|EACCES|EPERM|Permission denied|PermissionError|WinError 5\b|UnauthorizedAccess|Operation not permitted|0x80070005|E_ACCESSDENIED",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    /// <summary>
    /// Paths that are never the reason to ask (sandbox.md §2): Windows' own folders, which programs probe in the background
    /// (the crypto catalog under system32\catroot, for one) and nobody grants a project, and Mason's own writable roots (the
    /// sandbox home and temp, the allowed folders), which the sandbox already lets the command write.
    /// </summary>
    static bool NeverAsk(string path, IReadOnlyList<string>? ownAreas)
    {
        try
        {
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (windows.Length > 0 && CodeSandboxProject.Within(windows, path)) return true;
            return ownAreas != null && ownAreas.Any(area => CodeSandboxProject.Within(area, path));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    /// <param name="ownAreas">The sandbox's writable areas (the project, its sandbox home and temp, allowed folders).</param>
    public static Finding? Detect(string command, string output, string workspaceRoot, bool refusedToStart = false, IReadOnlyList<string>? refused = null, IReadOnlyList<string>? ownAreas = null)
    {
        string shown = command.Length > 120 ? command[..119] + "…" : command;
        if (refusedToStart) return new(false, null, "This was blocked by the sandbox", $"The sandbox would not start `{shown}`.");
        // §2: only refusals the failure can be tied to count: the output names the path, or says access was denied.
        // A program that probes a system file and then fails for its own reason (an intended exit 1) is not blocked.
        if (refused is { Count: > 0 })
        {
            bool denied = DenialSigns.IsMatch(output);
            refused = refused.Where(p => !NeverAsk(p, ownAreas) && (denied || output.Contains(p, StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(Path.TrimEndingDirectorySeparator(p)) is { Length: > 2 } leaf && output.Contains(leaf, StringComparison.OrdinalIgnoreCase))).ToArray();
        }
        // §2: the paths the sandbox itself recorded come first; the output is only a fallback.
        if (refused is { Count: > 0 })
        {
            var outside = refused.Where(p => !CodeSandboxProject.Within(workspaceRoot, p)).ToArray();
            if (outside.Length == 0)
                // §3: a protected project path (.git/hooks, .vscode, ...); only running outside the sandbox can change it.
                return new(false, null, "This was blocked by the sandbox", $"`{shown}` couldn't change {Path.GetRelativePath(workspaceRoot, refused[0])}, which commands in the sandbox may not change.");
            refused = outside;
            var first = refused[0];
            var folder = CodeSandboxRoots.Suggest(first, workspaceRoot);
            var more = refused.Count > 1 ? $" (and {refused.Count - 1} more)" : "";
            return new(false, null, "This was blocked by the sandbox", $"`{shown}` couldn't write {first}{more} outside the project from the sandbox.") { Folder = folder };
        }
        if (NetworkSigns.IsMatch(output))
        {
            var host = Hosts.Matches(output).Select(m => m.Groups["host"].Value).FirstOrDefault(h => !h.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && !h.Equals("localhost", StringComparison.OrdinalIgnoreCase));
            return new(true, host, "This needs the internet", $"`{shown}` couldn't reach {host ?? "the internet"} from the sandbox.");
        }
        foreach (Match write in WriteSigns.Matches(output))
        {
            var path = write.Groups["path"].Value;
            if (path.Length == 0) continue;
            string full;
            try { full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(workspaceRoot, path)); } catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            // Mason's own roots (its sandbox temp, say) are writable already: a denial there has another cause.
            if (NeverAsk(full, ownAreas)) continue;
            if (!full.StartsWith(Path.TrimEndingDirectorySeparator(workspaceRoot) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                return new(false, null, "This was blocked by the sandbox", $"`{shown}` couldn't write {path} outside the project from the sandbox.") { Folder = CodeSandboxRoots.Suggest(full, workspaceRoot) };
        }
        return null;
    }
}

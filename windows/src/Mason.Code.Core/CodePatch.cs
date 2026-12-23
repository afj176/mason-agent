namespace Mason.Code;

/// <summary>apply_patch (docs/design/harness-parity.md §6): the Codex patch format (V4A), as on Linux and macOS.
/// <code>
/// *** Begin Patch
/// *** Add File: path        then the file's lines, each starting with +
/// *** Update File: path     optionally *** Move to: new/path, then hunks: "@@ context" lines and
///                           lines starting with " " (kept), "-" (removed) or "+" (added)
/// *** Delete File: path
/// *** End Patch
/// </code></summary>
public static class CodePatch
{
    public sealed class Hunk
    {
        /// <summary>The "@@ …" lines before it, to find the right place.</summary>
        public List<string> Anchors { get; } = [];
        public List<string> Before { get; } = [];
        public List<string> After { get; } = [];
        /// <summary>For each line of <see cref="After"/>: which line of <see cref="Before"/> it is, or -1 for an added one.</summary>
        internal List<int> Kept { get; } = [];
        internal void Keep(string line) { Kept.Add(Before.Count); Before.Add(line); After.Add(line); }
        internal void Add(string line) { Kept.Add(-1); After.Add(line); }
        /// <summary>"*** End of File": the hunk ends the file.</summary>
        public bool AtEnd { get; set; }
        internal bool Empty => Before.Count == 0 && After.Count == 0;
    }
    public enum Kind { Add, Update, Delete }
    public sealed class FileOp
    {
        public Kind Kind { get; init; }
        public string Path { get; init; } = "";
        public string MoveTo { get; set; } = "";
        /// <summary>Add: the new file.</summary>
        public string Content { get; set; } = "";
        public List<Hunk> Hunks { get; } = [];
    }

    /// <summary>The tool's description, as Codex offers it.</summary>
    public const string Description =
        "Change files with a patch in the Codex format. input is the whole patch:\n" +
        "*** Begin Patch\n" +
        "*** Add File: path/new.txt\n+first line\n+second line\n" +
        "*** Update File: path/old.py\n*** Move to: path/renamed.py   (optional)\n@@ def total(xs):   (optional context line to find the place)\n" +
        " unchanged line\n-removed line\n+added line\n" +
        "*** Delete File: path/gone.txt\n" +
        "*** End Patch\n" +
        "Keep about three unchanged lines around each change. Nothing is written unless every part applies. The result shows the changed lines, numbered.";

    static List<string> TextLines(string text)
    {
        var lines = text.Split('\n').ToList();
        if (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        for (int i = 0; i < lines.Count; i++) if (lines[i].EndsWith('\r')) lines[i] = lines[i][..^1];
        return lines;
    }
    static string After(string line, string prefix) => line[prefix.Length..].Trim();

    /// <summary>Reads a patch. Throws <see cref="InvalidDataException"/> naming the line that is wrong.</summary>
    public static List<FileOp> Parse(string text)
    {
        var lines = TextLines(text);
        int i = 0;
        while (i < lines.Count && lines[i].Trim().Length == 0) i++;
        if (i >= lines.Count || lines[i].Trim() != "*** Begin Patch") throw new InvalidDataException("The patch must start with *** Begin Patch.");
        i++;
        var ops = new List<FileOp>();
        bool ended = false;
        while (i < lines.Count)
        {
            var head = lines[i].Trim();
            if (head == "*** End Patch") { ended = true; break; }
            if (head.Length == 0) { i++; continue; }
            FileOp op;
            if (head.StartsWith("*** Add File:", StringComparison.Ordinal))
            {
                op = new() { Kind = Kind.Add, Path = After(head, "*** Add File:") };
                i++;
                var content = new System.Text.StringBuilder();
                while (i < lines.Count && !lines[i].StartsWith("***", StringComparison.Ordinal))
                {
                    if (lines[i].Length == 0 || lines[i][0] != '+') throw new InvalidDataException($"Line {i + 1} of the patch: every line of an added file starts with +.");
                    content.Append(lines[i][1..]).Append('\n');
                    i++;
                }
                op.Content = content.ToString();
            }
            else if (head.StartsWith("*** Delete File:", StringComparison.Ordinal))
            {
                op = new() { Kind = Kind.Delete, Path = After(head, "*** Delete File:") };
                i++;
            }
            else if (head.StartsWith("*** Update File:", StringComparison.Ordinal))
            {
                op = new() { Kind = Kind.Update, Path = After(head, "*** Update File:") };
                i++;
                if (i < lines.Count && lines[i].Trim().StartsWith("*** Move to:", StringComparison.Ordinal)) { op.MoveTo = After(lines[i].Trim(), "*** Move to:"); i++; }
                var hunk = new Hunk();
                void Flush() { if (!hunk.Empty) op.Hunks.Add(hunk); hunk = new Hunk(); }
                while (i < lines.Count)
                {
                    var body = lines[i];
                    if (body.StartsWith("*** End of File", StringComparison.Ordinal)) { hunk.AtEnd = true; i++; continue; }
                    if (body.StartsWith("***", StringComparison.Ordinal)) break;
                    if (body.StartsWith("@@", StringComparison.Ordinal))
                    {
                        if (!hunk.Empty) Flush();
                        var anchor = body[2..].Trim();
                        if (anchor.Length > 0) hunk.Anchors.Add(anchor);
                    }
                    // A blank line in a hunk is an unchanged blank line.
                    else if (body.Length == 0) hunk.Keep("");
                    else if (body[0] == ' ') hunk.Keep(body[1..]);
                    else if (body[0] == '-') hunk.Before.Add(body[1..]);
                    else if (body[0] == '+') hunk.Add(body[1..]);
                    else throw new InvalidDataException($"Line {i + 1} of the patch: a hunk line starts with a space, - or +.");
                    i++;
                }
                Flush();
                if (op.Hunks.Count == 0 && op.MoveTo.Length == 0) throw new InvalidDataException($"The update of {op.Path} has no changes.");
            }
            else throw new InvalidDataException($"Line {i + 1} of the patch: expected *** Add File:, *** Update File:, *** Delete File: or *** End Patch, found \"{(head.Length > 80 ? head[..80] : head)}\".");
            if (op.Path.Length == 0) throw new InvalidDataException("A file in the patch has no path.");
            ops.Add(op);
        }
        if (!ended) throw new InvalidDataException("The patch must end with *** End Patch.");
        if (ops.Count == 0) throw new InvalidDataException("The patch changes nothing.");
        return ops;
    }

    static string Squeeze(string line, int level) => level switch { 0 => line, 1 => line.TrimEnd(), _ => line.Trim() };

    /// <summary>Where <paramref name="wanted"/> starts in <paramref name="lines"/> at or after <paramref name="from"/>,
    /// comparing at a level of leniency; -1 when nowhere.</summary>
    static int FindBlock(List<string> lines, IReadOnlyList<string> wanted, int from, int level, bool atEnd)
    {
        if (wanted.Count > lines.Count) return -1;
        int last = lines.Count - wanted.Count;
        bool Same(int start) { for (int j = 0; j < wanted.Count; j++) if (Squeeze(lines[start + j], level) != Squeeze(wanted[j], level)) return false; return true; }
        if (atEnd && last >= from && Same(last)) return last;
        for (int start = from; start <= last; start++) if (Same(start)) return start;
        return -1;
    }

    /// <summary>Applies an update's hunks to a file's text, matching exactly first, then ignoring trailing spaces, then all
    /// surrounding spaces. A hunk that only adds lines and names no place adds them at the end. Every line keeps its own
    /// line ending, and added lines take the one most of the file has (docs/design/review-fixes.md §24); the file keeps its
    /// final newline, or has none. Throws <see cref="CodeSnippetMismatchException"/> naming the hunk that does not match.</summary>
    public static string Apply(string original, IReadOnlyList<Hunk> hunks, string path)
    {
        bool finalNewline = original.Length == 0 || original.EndsWith('\n');
        var (lines, ends) = Split(original);
        string usual = ends.Count(e => e == "\r\n") > ends.Count(e => e == "\n") ? "\r\n" : "\n";
        int cursor = 0, number = 0;
        foreach (var hunk in hunks)
        {
            number++;
            int from = cursor;
            // The @@ lines narrow where to look: each is found in turn.
            string? unknown = null;
            foreach (var anchor in hunk.Anchors)
            {
                int found = -1;
                for (int level = 0; level < 3 && found < 0; level++) found = FindBlock(lines, [anchor], from, level, false);
                if (found >= 0) from = found + 1; else unknown ??= anchor;
            }
            int at = -1, loose = 0;
            if (hunk.Before.Count == 0) at = hunk.AtEnd || hunk.Anchors.Count == 0 ? lines.Count : unknown == null ? from : -1;
            else
                // A hunk may come before the previous one's place.
                foreach (int start in new[] { from, 0 })
                    for (int level = 0; level < 3 && at < 0; level++) { at = FindBlock(lines, hunk.Before, start, level, hunk.AtEnd); loose = level; }
            if (at < 0)
                throw new CodeSnippetMismatchException($"Hunk {number} of {path} does not match the file. Its lines were:" + string.Concat((hunk.Before.Count == 0 ? ["@@ " + unknown] : hunk.Before.Take(6)).Select(l => "\n  " + l)) +
                    "\nRead the file and make the patch against its current text.");
            // A line the hunk keeps is the file's own; only when it was found by its text alone does it take the hunk's indentation.
            var text = hunk.Kept.Select((k, j) => k >= 0 && loose < 2 ? lines[at + k] : hunk.After[j]).ToArray();
            var endings = hunk.Kept.Select(k => k >= 0 ? ends[at + k] : usual).ToArray();
            lines.RemoveRange(at, hunk.Before.Count); ends.RemoveRange(at, hunk.Before.Count);
            lines.InsertRange(at, text); ends.InsertRange(at, endings);
            cursor = at + text.Length;
        }
        var output = new System.Text.StringBuilder();
        for (int j = 0; j < lines.Count; j++) output.Append(lines[j]).Append(j + 1 == lines.Count && !finalNewline ? "" : ends[j].Length > 0 ? ends[j] : usual);
        return output.ToString();
    }

    /// <summary>A file's lines, and the line ending of each: "\r\n", "\n", or "" for a last line that has none.</summary>
    static (List<string> Lines, List<string> Ends) Split(string text)
    {
        var lines = new List<string>(); var ends = new List<string>();
        for (int start = 0; start < text.Length;)
        {
            int stop = text.IndexOf('\n', start);
            string line = stop < 0 ? text[start..] : text[start..stop];
            bool crlf = stop >= 0 && line.EndsWith('\r');
            lines.Add(crlf ? line[..^1] : line); ends.Add(stop < 0 ? "" : crlf ? "\r\n" : "\n");
            start = stop < 0 ? text.Length : stop + 1;
        }
        return (lines, ends);
    }
}

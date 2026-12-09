using Mason;
using Mason.Code;

// /files in mason: the project's files the terminal way — a tree, a finder, a numbered printout — and @path in a
// request attaches a file the way the app's @ picker does (CodeFileMentions).
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed partial class Interactive
{
    const int TreeRows = 200, FoundRows = 20, ShownLines = 200;
    List<string> lastFound = [];

    string[] ProjectFiles() => scope.Files(".", 1000).Files;

    void Files(string rest)
    {
        rest = rest.Trim();
        string[] files;
        try { files = ProjectFiles(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Term.Line(Term.Paint(Term.Yellow, "  The files could not be listed: " + e.Message)); return; }
        var marks = CodeFileMentions.Marks(session);
        if (rest.Length == 0)
        {
            Term.Line(Term.Paint(Term.Dim, $"  {files.Length} files in {Path.GetFileName(scope.Root.TrimEnd('\\', '/'))}"));
            var rows = CodeFileMentions.Tree(files, marks);
            foreach (var row in rows.Take(TreeRows))
            {
                var mark = row.Mark.Length > 0 ? Term.Paint(Term.Yellow, row.Mark) + " " : "  ";
                Term.Line("  " + mark + new string(' ', row.Depth * 2) + (row.Folder ? Term.Paint(Term.Dim, row.Name) : row.Name));
            }
            if (rows.Count > TreeRows) Term.Line(Term.Paint(Term.Dim, $"  … {rows.Count - TreeRows} more. /files TEXT finds a file."));
            return;
        }
        if (rest.StartsWith("show", StringComparison.OrdinalIgnoreCase) && (rest.Length == 4 || char.IsWhiteSpace(rest[4]))) { Show(rest[4..].Trim(), files); return; }
        lastFound = CodeFileMentions.Suggest(rest, files, FoundRows).ToList();
        if (lastFound.Count == 0) { Term.Line(Term.Paint(Term.Dim, "  No file matches " + rest + ".")); return; }
        for (int i = 0; i < lastFound.Count; i++)
        {
            var mark = marks.GetValueOrDefault(lastFound[i], "");
            Term.Line("  " + Term.Paint(Term.Dim, (i + 1).ToString().PadLeft(2)) + "  " + (mark.Length > 0 ? Term.Paint(Term.Yellow, mark) + " " : "") + lastFound[i]);
        }
        Term.Line(Term.Paint(Term.Dim, "  /files show N prints one. @path in a request attaches it."));
    }

    void Show(string args, string[] files)
    {
        if (args.Length == 0) { Term.Line(Term.Paint(Term.Dim, "  /files show PATH|N [line]")); return; }
        var words = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int start = 1;
        if (words.Length > 1 && int.TryParse(words[^1], out var line) && line > 0) { start = line; words = words[..^1]; }
        var name = string.Join(' ', words).Trim('"').Replace('\\', '/');
        if (name.StartsWith('@')) name = name[1..];
        string? path = int.TryParse(name, out var number) && number >= 1 && number <= lastFound.Count ? lastFound[number - 1]
            : files.FirstOrDefault(f => f.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? CodeFileMentions.Suggest(name, files, 1).FirstOrDefault();
        if (path == null) { Term.Line(Term.Paint(Term.Dim, "  No file matches " + name + ".")); return; }
        string content;
        try { content = scope.Read(path).Content; }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { Term.Line(Term.Paint(Term.Yellow, "  " + path + " can't be shown here: " + e.Message)); return; }
        var lines = content.Replace("\r\n", "\n").Split('\n');
        if (lines.Length > 1 && lines[^1].Length == 0) lines = lines[..^1];
        start = Math.Min(start, Math.Max(1, lines.Length));
        int end = Math.Min(lines.Length, start + ShownLines - 1);
        Term.Line("  " + Term.Paint(Term.Bold, path));
        for (int i = start; i <= end; i++) Term.Line(Term.Paint(Term.Dim, i.ToString().PadLeft(5) + " ") + " " + lines[i - 1]);
        if (end < lines.Length) Term.Line(Term.Paint(Term.Dim, $"  … lines {start}–{end} of {lines.Length}. /files show {(path.Contains(' ') ? "\"" + path + "\"" : path)} {end + 1} for more."));
    }

    /// <summary>Files named with @ in a request become references for this run, like the app's @ picker.</summary>
    void AttachMentions(string input)
    {
        if (!input.Contains('@')) return;
        string[] files;
        try { files = ProjectFiles(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        var added = CodeFileMentions.Attach(session, input, files);
        foreach (var path in added) Term.Line(Term.Paint(Term.Dim, "  Attached @" + path));
        if (added.Count > 0) store.Save(session);
    }
}

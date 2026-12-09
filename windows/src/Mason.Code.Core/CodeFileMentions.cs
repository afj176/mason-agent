namespace Mason.Code;

/// <summary>
/// Files named with @ in a request, and the file finder behind the Files panel, Ctrl+P and the @ picker.
/// The same rules are in macOS FileMentions.swift and Linux core/file_mentions.cpp.
/// </summary>
public static class CodeFileMentions
{
    /// <summary>The most files one session keeps as references (CodeSession checks the same number).</summary>
    public const int ReferenceLimit = 6;
    public const string FilterHint = "Filter files (Ctrl+P)";
    public const string ButtonTip = "Browse the project's files (Ctrl+Shift+E)";

    /// <summary>The partial name after an @ that the caret is in, or null when the caret is not in one.</summary>
    public static string? Typing(string text, int caret)
    {
        caret = Math.Clamp(caret, 0, text.Length);
        int start = caret;
        while (start > 0 && !char.IsWhiteSpace(text[start - 1]) && text[start - 1] != '@') start--;
        if (start == 0 || text[start - 1] != '@') return null;
        // An @ inside a word (an email address) is not a mention.
        if (start >= 2 && !char.IsWhiteSpace(text[start - 2])) return null;
        return text[start..caret];
    }

    /// <summary>Replaces the @partial the caret is in with @path and a space; returns the new text and caret.</summary>
    public static (string Text, int Caret) Insert(string text, int caret, string path)
    {
        var typed = Typing(text, caret) ?? "";
        int start = caret - typed.Length - 1;
        if (start < 0 || text[start] != '@') { start = caret; text = text.Insert(caret, "@"); caret++; }
        int end = caret;
        while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
        var inserted = "@" + Quote(path) + " ";
        var result = text[..start] + inserted + text[end..].TrimStart(' ');
        return (result, start + inserted.Length);
    }

    static string Quote(string path) => path.Contains(' ') ? "\"" + path + "\"" : path;

    /// <summary>Workspace files named as @path or @"path with spaces" in a request, in order, without repeats.</summary>
    public static IReadOnlyList<string> Find(string text, IReadOnlyCollection<string> files)
    {
        var found = new List<string>();
        var exact = new HashSet<string>(files, StringComparer.Ordinal);
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '@' || i > 0 && !char.IsWhiteSpace(text[i - 1])) continue;
            string token;
            if (i + 1 < text.Length && text[i + 1] == '"')
            {
                int close = text.IndexOf('"', i + 2);
                if (close < 0) continue;
                token = text[(i + 2)..close]; i = close;
            }
            else
            {
                int end = i + 1;
                while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
                token = text[(i + 1)..end].TrimEnd('.', ',', ';', ':', '!', '?', ')', '\'', '"'); i = end - 1;
            }
            token = token.Replace('\\', '/');
            if (token.StartsWith("./", StringComparison.Ordinal)) token = token[2..];
            if (token.Length == 0) continue;
            var match = exact.Contains(token) ? token : files.FirstOrDefault(f => f.Equals(token, StringComparison.OrdinalIgnoreCase));
            if (match != null && !found.Contains(match)) found.Add(match);
        }
        return found;
    }

    /// <summary>
    /// Files matching what was typed: the name starting with it first, then the name containing it,
    /// then the path containing it, then the letters in order; shorter paths first within each.
    /// </summary>
    public static IReadOnlyList<string> Suggest(string query, IEnumerable<string> files, int limit = 8)
    {
        query = query.Trim().Replace('\\', '/');
        if (query.Length == 0) return files.OrderBy(f => f.Count(c => c == '/')).ThenBy(f => f.Length).ThenBy(f => f, StringComparer.OrdinalIgnoreCase).Take(limit).ToList();
        var ranked = new List<(int Rank, string Path)>();
        foreach (var file in files)
        {
            var name = file[(file.LastIndexOf('/') + 1)..];
            int rank = name.StartsWith(query, StringComparison.OrdinalIgnoreCase) ? 0
                : name.Contains(query, StringComparison.OrdinalIgnoreCase) ? 1
                : file.Contains(query, StringComparison.OrdinalIgnoreCase) ? 2
                : InOrder(file, query) ? 3 : -1;
            if (rank >= 0) ranked.Add((rank, file));
        }
        return ranked.OrderBy(r => r.Rank).ThenBy(r => r.Path.Length).ThenBy(r => r.Path, StringComparer.OrdinalIgnoreCase).Take(limit).Select(r => r.Path).ToList();
    }

    static bool InOrder(string file, string query)
    {
        int at = 0;
        foreach (var c in file) if (at < query.Length && char.ToLowerInvariant(c) == char.ToLowerInvariant(query[at])) at++;
        return at == query.Length;
    }

    /// <summary>Adds the files a request names to the session's references, up to the limit; returns the ones added.</summary>
    public static IReadOnlyList<string> Attach(CodeSession session, string request, IReadOnlyCollection<string> files)
    {
        var added = new List<string>();
        foreach (var path in Find(request, files))
        {
            if (session.References.Contains(path, StringComparer.OrdinalIgnoreCase)) continue;
            if (session.References.Count >= ReferenceLimit) break;
            session.References.Add(path); added.Add(path);
        }
        return added;
    }

    /// <summary>The file tree as text for the command line: folders end in /, changed files carry their mark.</summary>
    public static IReadOnlyList<(int Depth, string Name, bool Folder, string Mark)> Tree(IEnumerable<string> files, IReadOnlyDictionary<string, string> marks)
    {
        var rows = new List<(int, string, bool, string)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files.OrderBy(f => f, Comparer<string>.Create(CompareTreeOrder)))
        {
            var parts = file.Split('/'); var key = "";
            for (int i = 0; i < parts.Length; i++)
            {
                key = i == 0 ? parts[0] : key + "/" + parts[i];
                bool folder = i < parts.Length - 1;
                if (!seen.Add(key + (folder ? "/" : ""))) continue;
                rows.Add((i, parts[i] + (folder ? "/" : ""), folder, folder ? "" : marks.GetValueOrDefault(file, "")));
            }
        }
        return rows;
    }

    // Folders before files at each level, then by name, the way the Files panel shows them.
    static int CompareTreeOrder(string a, string b)
    {
        var x = a.Split('/'); var y = b.Split('/');
        for (int i = 0; i < Math.Min(x.Length, y.Length); i++)
        {
            bool fx = i < x.Length - 1, fy = i < y.Length - 1;
            if (fx != fy) return fx ? -1 : 1;
            int c = string.Compare(x[i], y[i], StringComparison.OrdinalIgnoreCase);
            if (c != 0) return c;
        }
        return x.Length.CompareTo(y.Length);
    }

    /// <summary>A/M marks for the files a session changed (restored changes excluded).</summary>
    public static Dictionary<string, string> Marks(CodeSession session) =>
        session.Changes.Where(c => !c.Restored).GroupBy(c => c.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last().Before == null ? "A" : "M", StringComparer.OrdinalIgnoreCase);
}

using System.Text.RegularExpressions;

namespace Mason.Code;

/// <summary>
/// The changed lines of an edit as the question about it shows them, each with its sign (docs/design/review-fixes.md §22).
/// What it leaves out it says in its last line: "… 240 more changed lines". The app's card scrolls, so it gets more lines
/// than a terminal prints.
/// </summary>
public static partial class CodeEditRows
{
    const string EndingsOnly = "Only line endings or final newline changed";
    /// <summary>A longer line than this is hardly written by hand. Of such a line the part around its change shows.</summary>
    const int LongLine = 1000;

    /// <summary>What the question about one file shows. No text before means that the file is new.</summary>
    public static string Question(string? before, string after) => string.Join('\n', Cut(Changed(before, after), 400));

    /// <summary>The same for the files of a patch: every file is named, and their lines share the room.</summary>
    public static string Question(IEnumerable<(string Title, string? Before, string? After)> files)
    {
        var rows = new List<string>(); int room = 400;
        foreach (var file in files)
        {
            rows.Add(file.Title);
            var own = Cut(Changed(file.Before, file.After ?? ""), Math.Min(100, room));
            rows.AddRange(own); room = Math.Max(0, room - own.Count);
        }
        return string.Join('\n', rows);
    }

    /// <summary>At most <paramref name="most"/> of these lines, and what is missing then. Where there is less room they can be cut
    /// again: the numbers add up.</summary>
    public static IReadOnlyList<string> Cut(IReadOnlyList<string> rows, int most)
    {
        if (rows.Count <= most) return rows;
        // What replaces a long part comes after all of its old lines, so half of the room that is left is for the new ones.
        int old = most, end, stop;
        while (old > 0 && Added(rows[old - 1])) old--;
        while (old > 0 && Removed(rows[old - 1])) old--;
        for (end = old; end < rows.Count && Removed(rows[end]);) end++;
        for (stop = end; stop < rows.Count && Added(rows[stop]);) stop++;
        int instead = Math.Min(stop - end, Math.Max((most - old) / 2, most - end));
        long lines = 0, files = 0;
        foreach (var row in rows.Take(end).Skip(most - instead).Concat(rows.Skip(end + instead)))
        {
            if (Removed(row) || Added(row) || row == EndingsOnly) lines++;
            else if (Missing().Match(row) is { Success: true } cut) { lines += Number(cut.Groups[1]); files += Number(cut.Groups[2]); }
            else files++;
        }
        return [.. rows.Take(most - instead), .. rows.Skip(end).Take(instead), "… " + string.Join(" and ", new[] { Counted(lines, "changed line"), Counted(files, "file") }.Where(part => part.Length > 0))];
    }

    static bool Removed(string row) => row.StartsWith("- ", StringComparison.Ordinal);
    static bool Added(string row) => row.StartsWith("+ ", StringComparison.Ordinal);
    static string Counted(long count, string what) => count == 0 ? "" : count + " more " + what + (count == 1 ? "" : "s");
    static long Number(Group group) => long.TryParse(group.Value, out var number) ? number : 0;
    /// <summary>A line that <see cref="Cut"/> added.</summary>
    [GeneratedRegex(@"^… (?=\d)(?:(\d{1,9}) more changed lines?)?(?: and )?(?:(\d{1,9}) more files?)?$")] private static partial Regex Missing();

    static List<string> Changed(string? before, string after)
    {
        var rows = CodeProtocol.Diff(before, after).Where(row => row.Kind != ' ' && (row.Kind != '@' || row.Text == EndingsOnly)).ToList();
        var shown = new List<string>();
        for (int i = 0; i < rows.Count;)
        {
            if (rows[i].Kind == '@') { shown.Add(rows[i++].Text); continue; }
            // The old lines of a place, then the new ones. A long line is compared with the one it becomes.
            int added = i, next;
            while (added < rows.Count && rows[added].Kind == '-') added++;
            for (next = added; next < rows.Count && rows[next].Kind == '+';) next++;
            for (int k = i; k < next; k++)
            {
                int other = k < added ? added + k - i : i + k - added;
                shown.Add(rows[k].Kind + " " + Around(rows[k].Text, k < added ? other < next ? rows[other].Text : null : other < added ? rows[other].Text : null));
            }
            i = next;
        }
        return shown;
    }

    /// <summary>A line as it is, or of a very long one the part where it differs from the other, and how much is left out.</summary>
    static string Around(string line, string? other)
    {
        if (line.Length <= LongLine) return line;
        int from = 0;
        while (from < Math.Min(line.Length, other?.Length ?? 0) && line[from] == other![from]) from++;
        // A few words before it, and no picture character cut in two.
        from = from < 80 ? 0 : Math.Min(from - 40, line.Length - LongLine / 2);
        if (from > 0 && char.IsLowSurrogate(line[from])) from--;
        int to = line.Length - from <= LongLine + 40 ? line.Length : from + LongLine;
        if (to < line.Length && char.IsLowSurrogate(line[to])) to--;
        return (from > 0 ? "… " + from + " characters … " : "") + line[from..to] + (to < line.Length ? " … " + (line.Length - to) + " more characters" : "");
    }

    /// <summary>The lines that two long texts share when few of them differ, as pairs of places from the top. The work grows with
    /// the changed lines and not with the length of the file (Myers' method). Null when more than <paramref name="most"/> differ.</summary>
    internal static List<(int Left, int Right)>? Shared(string[] left, string[] right, int from, int n, int m, int most = 2000)
    {
        if (Math.Abs(n - m) > most) return null;
        // For every diagonal (place on the left minus place on the right), how far down it gets with so many changed lines.
        var reach = new int[2 * most + 3]; int middle = most + 1; var steps = new List<int[]>();
        for (int d = 0; d <= most; d++)
        {
            for (int k = -d; k <= d; k += 2)
            {
                int x = k == -d || k != d && reach[middle + k - 1] < reach[middle + k + 1] ? reach[middle + k + 1] : reach[middle + k - 1] + 1;
                while (x < n && x - k < m && left[from + x] == right[from + x - k]) x++;
                reach[middle + k] = x;
                if (k == n - m && x >= n) return Back(d);
            }
            steps.Add(reach[(middle - d)..(middle + d + 1)]);
        }
        return null;

        List<(int, int)> Back(int d)
        {
            var pairs = new List<(int, int)>(); int x = n, y = m;
            for (; d > 0; d--)
            {
                int Reach(int diagonal) => steps[d - 1][diagonal + d - 1];
                int k = x - y; bool added = k == -d || k != d && Reach(k - 1) < Reach(k + 1);
                int before = added ? Reach(k + 1) : Reach(k - 1), begun = added ? before : before + 1;
                while (x > begun) pairs.Add((--x, --y));
                x = before; y = before - (added ? k + 1 : k - 1);
            }
            while (x > 0) pairs.Add((--x, --y));
            pairs.Reverse(); return pairs;
        }
    }
}

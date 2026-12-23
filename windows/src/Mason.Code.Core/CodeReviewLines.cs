namespace Mason.Code;

/// <summary>docs/design/review-fixes.md §25: a review comment stays with its line while a run changes the file under it.</summary>
public static class CodeReviewLines
{
    /// <summary>The number a line has in a newer version of its file. When the line itself is gone, Same is false and the
    /// number is the place where it was.</summary>
    public static (int Line, bool Same) Now(string? was, string? now, int line)
    {
        if (was == now) return (line, true);
        int shift = 0;
        foreach (var row in CodeProtocol.Diff(was, now ?? ""))
        {
            if (row.Before >= line) return (line + shift, row.Before > line || row.Kind != '-');
            if (row.Kind == '+') shift++; else if (row.Kind == '-') shift--;
        }
        return (line + shift, true);
    }

    /// <summary>The comment on its line in the newer version of the file. One whose line is gone, or that was written on
    /// another version, stays as it is: sending it asks for its current line.</summary>
    public static CodeReviewComment Follow(CodeReviewComment comment, CodeChange was, CodeChange now)
    {
        if (comment.Revision != was.AfterHash) return comment;
        var (line, same) = comment.Original ? Now(was.Before, now.Before, comment.Line) : Now(was.After, now.After, comment.Line);
        return same ? comment with { Revision = now.AfterHash, Line = line } : comment;
    }

    /// <summary>The row a comment stands under: its line, or the last line shown before it, or the end when no line is shown.
    /// A row that is no line has no numbers; -1 is above the first row.</summary>
    public static int Under(IReadOnlyList<(int? Before, int? After)> rows, bool original, int line)
    {
        int first = -1, under = -1;
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i] is (null, null)) continue;
            if (first < 0) first = i;
            if ((original ? rows[i].Before : rows[i].After) <= line) under = i;
        }
        return under >= 0 ? under : first >= 0 ? first - 1 : rows.Count - 1;
    }
}

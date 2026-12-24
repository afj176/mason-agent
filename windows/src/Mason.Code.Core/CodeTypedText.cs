namespace Mason.Code;

/// <summary>docs/design/review-fixes.md §25: what is typed in a message box stays when something else is put into it.</summary>
public static class CodeTypedText
{
    /// <summary>The box once <paramref name="words"/> are in it: an earlier message to change, a suggestion, the start of a
    /// command. What is typed follows them, on the same line when they end in a space and so begin it.</summary>
    /// <param name="offered">The words that can be put in here. One of them takes the place of another.</param>
    /// <returns>The text, and the caret's place behind the words.</returns>
    public static (string Text, int Caret) Put(string typed, string words, IEnumerable<string>? offered = null)
    {
        typed = typed.ReplaceLineEndings("\n"); words = words.ReplaceLineEndings("\n");
        bool begins = words.Length > 0 && char.IsWhiteSpace(words[^1]);
        if (typed == words || typed.StartsWith(begins ? words : words + "\n\n", StringComparison.Ordinal)) return (typed, words.Length);
        foreach (var other in offered ?? [])
        {
            var start = other.ReplaceLineEndings("\n");
            if (start.Length == 0) continue;
            if (typed.Trim() == start.Trim()) typed = "";
            else if (char.IsWhiteSpace(start[^1]) && typed.StartsWith(start, StringComparison.Ordinal)) typed = typed[start.Length..];
            else continue;
            break;
        }
        if (typed.Trim().Length == 0) return (words, words.Length);
        return begins ? (words + typed.TrimStart(), words.Length) : (words + "\n\n" + typed, words.Length);
    }
}

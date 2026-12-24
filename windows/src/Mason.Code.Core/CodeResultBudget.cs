namespace Mason.Code;

/// <summary>small-model-harness.md §2: what the model gets back from one tool is about a tenth of its window, between
/// 4,000 and 30,000 characters, keeping the start and the end. The activity and the UI keep the full text.</summary>
public static class CodeResultBudget
{
    public const int DefaultWindowTokens = 32 * 1024, MinCharacters = 4_000, MaxCharacters = 30_000;

    /// <summary>The cap in characters for a window of <paramref name="windowTokens"/> tokens (32K when unknown).</summary>
    public static int Characters(int? windowTokens) =>
        Math.Clamp((int)Math.Min(int.MaxValue, (long)(windowTokens is > 0 ? windowTokens.Value : DefaultWindowTokens) * 4 / 10), MinCharacters, MaxCharacters);

    /// <summary>The model's copy of a tool result: a file write is one line; anything longer than the cap keeps its
    /// start and end and says how much was left out and how to get it.</summary>
    public static string Fit(string tool, string state, string text, int? windowTokens) => FitIn(tool, state, text, Characters(windowTokens));
    /// <summary>The same with a cap of <paramref name="most"/> characters.</summary>
    public static string FitIn(string tool, string state, string text, int most)
    {
        // A write keeps its first line and any notes (type errors, checks); the echoed numbered file lines go.
        if (state == "Completed" && tool is "write_file" or "create_file" or "replace_file")
            text = string.Join("\n", text.ReplaceLineEndings("\n").Split('\n').Where((line, i) => i == 0 || !EchoedLine(line)));
        if (text.Length <= most) return text;
        int head = most * 2 / 3, tail = most - head;
        // Cut at line breaks when one is near, so a line is not split in the middle.
        int headEnd = text.LastIndexOf('\n', head); if (headEnd < head / 2) headEnd = head;
        int tailStart = text.IndexOf('\n', text.Length - tail); if (tailStart < 0 || tailStart > text.Length - tail / 2) tailStart = text.Length - tail;
        int omitted = tailStart - headEnd;
        return text[..headEnd] + "\n\n[" + omitted.ToString("N0") + " characters left out of the middle to fit the model's context. " + HowToGetMore(tool) + "]\n\n" + text[tailStart..];
    }

    static bool EchoedLine(string line) =>
        line.Trim() is "…" or "..." or "" || System.Text.RegularExpressions.Regex.IsMatch(line, @"^\s*\d+\t");

    static string HowToGetMore(string tool) => tool switch
    {
        "run_command" or "run_shell" or "run_workflow" => "Run a narrower command (filter the output, or write it to a file and read part of it) to see more.",
        "read_file" or "open_file" or "read_lines" => "Read a smaller range with offset and limit to see the rest.",
        "web_fetch" => "Call web_fetch again with an offset to read further.",
        "search_text" or "search_files" or "list_files" => "Narrow the search or the folder to see the rest.",
        _ => "Ask for a smaller part to see the rest."
    };
}

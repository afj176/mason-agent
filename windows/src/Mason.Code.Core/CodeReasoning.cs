namespace Mason.Code;

/// <summary>The model's thinking kept with each reply, so the conversation shows it the way Codex and Claude do.</summary>
public static class CodeReasoning
{
    /// <summary>How much thinking one reply keeps; longer thinking keeps its end, which leads into the reply.</summary>
    public const int Limit = 24_000;
    /// <summary>The header over finished thinking when its length was not recorded.</summary>
    public const string Caption = "Thought";
    /// <summary>run-fixes.md §1: a thought row starts folded, live and finished, in Code and Chat (Codex and Claude show a
    /// one-line "Thought for 12s" header that opens on click). Clicking the header opens it; that choice lasts for the row.</summary>
    public const bool StartsOpen = false;

    public static string Keep(string? reasoning)
    {
        var text = reasoning?.Trim() ?? "";
        return text.Length <= Limit ? text : "…" + text[^Limit..];
    }

    /// <summary>The header: "Thinking · 12s" while the model thinks, "Thought for 12s" when it ended, "Thought" when the
    /// time was not recorded.</summary>
    public static string Header(bool live, double? seconds) =>
        live ? "Thinking · " + CodeLiveTurn.Elapsed(seconds ?? 0)
        : seconds is double s ? "Thought for " + CodeLiveTurn.Elapsed(Math.Max(1, s)) : Caption;
}

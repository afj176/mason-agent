namespace Mason.Code;

/// <summary>The model's thinking kept with each reply, so the conversation shows it the way Codex and Claude do.</summary>
public static class CodeReasoning
{
    /// <summary>How much thinking one reply keeps; longer thinking keeps its end, which leads into the reply.</summary>
    public const int Limit = 24_000;
    /// <summary>The header over finished thinking.</summary>
    public const string Caption = "Thought";

    public static string Keep(string? reasoning)
    {
        var text = reasoning?.Trim() ?? "";
        return text.Length <= Limit ? text : "…" + text[^Limit..];
    }
}
